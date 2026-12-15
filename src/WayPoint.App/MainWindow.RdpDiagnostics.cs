using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Forms.Integration;

namespace WayPoint.App;

public partial class MainWindow
{
    private void RdpEnvironmentDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var snapshot = RdpEnvironmentDiagnostics.Inspect();
        var dialog = new Window
        {
            Owner = this,
            Title = "Remote Desktop environment check",
            Width = 640,
            Height = 500,
            MinWidth = 560,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize
        };
        dialog.SetResourceReference(BackgroundProperty, "PanelBrush");

        var content = new StackPanel { Margin = new Thickness(22) };
        content.Children.Add(new TextBlock
        {
            Text = "Check this computer's Remote Desktop components",
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        });
        var description = new TextBlock
        {
            Text = "These checks are local only. They do not contact a remote host or inspect saved connection credentials.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        content.Children.Add(description);

        var systemInfo = new TextBlock
        {
            Text = $"{snapshot.Windows} · {snapshot.Runtime} · {snapshot.ProcessArchitecture} process · {snapshot.OperatingSystemArchitecture} OS",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        systemInfo.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        content.Children.Add(systemInfo);

        var checks = new StackPanel();
        content.Children.Add(checks);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0), MinHeight = 38 };
        result.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        content.Children.Add(result);

        void RenderChecks(IEnumerable<EnvironmentCheck> items)
        {
            checks.Children.Clear();
            foreach (var item in items)
            {
                var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var status = new TextBlock
                {
                    Text = item.Status == EnvironmentCheckStatus.Ready ? "Ready" : "Check",
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Top
                };
                status.SetResourceReference(TextBlock.ForegroundProperty, item.Status == EnvironmentCheckStatus.Ready ? "AccentBrush" : "MutedBrush");
                AutomationProperties.SetName(status, $"{item.Name}: {status.Text}");
                row.Children.Add(status);
                var details = new StackPanel();
                var name = new TextBlock { Text = item.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
                name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                var detail = new TextBlock { Text = item.Detail, TextWrapping = TextWrapping.Wrap };
                detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                details.Children.Add(name);
                details.Children.Add(detail);
                Grid.SetColumn(details, 1);
                row.Children.Add(details);
                checks.Children.Add(row);
            }
        }

        RenderChecks(snapshot.Checks);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(22, 10, 22, 18) };
        var testControl = new Button { Content = "Test local control", MinWidth = 132, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(testControl, "Test local Remote Desktop control without connecting");
        testControl.Click += async (_, _) =>
        {
            result.Text = "Initializing the local Remote Desktop control. No network connection will be made…";
            testControl.IsEnabled = false;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            try
            {
                var activation = TestLocalRdpControl(dialog);
                result.Text = activation.Detail;
                RenderChecks(snapshot.Checks.Append(activation));
                result.SetResourceReference(TextBlock.ForegroundProperty, activation.Status == EnvironmentCheckStatus.Ready ? "AccentBrush" : "TextBrush");
            }
            catch (Exception ex)
            {
                DiagnosticLog.Write("Unexpected RDP environment diagnostic failure", ex);
                var failure = new EnvironmentCheck("Remote Desktop control activation", EnvironmentCheckStatus.Attention,
                    "The local control check could not finish. See the redacted WayPoint log; no remote host was contacted.");
                result.Text = failure.Detail;
                RenderChecks(snapshot.Checks.Append(failure));
                result.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            }
            finally { testControl.IsEnabled = true; }
        };
        var copy = new Button { Content = "Copy report", MinWidth = 100, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(copy, "Copy safe Remote Desktop environment report");
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(RdpEnvironmentDiagnostics.Inspect().ToSafeReport());
                result.Text = "A safe environment report was copied. It contains no host names, user names, credentials, or connection profiles.";
            }
            catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
            {
                result.Text = "The report could not be copied. No data was sent.";
            }
        };
        var close = new Button { Content = "Close", MinWidth = 90, MinHeight = 34, IsCancel = true };
        close.Click += (_, _) => dialog.Close();
        actions.Children.Add(testControl);
        actions.Children.Add(copy);
        actions.Children.Add(close);
        dialog.Content = CreateScrollableDialogLayout(content, actions);
        dialog.Loaded += (_, _) => close.Focus();
        ApplyDialogFrame(dialog);
        dialog.ShowDialog();
    }

    private static EnvironmentCheck TestLocalRdpControl(Window owner)
    {
        var preflight = RdpEnvironmentDiagnostics.InspectRdpRegistration();
        if (preflight.Status != EnvironmentCheckStatus.Ready)
            return new EnvironmentCheck("Remote Desktop control activation", EnvironmentCheckStatus.Attention, "Preflight failed; the local control was not created");

        Window? probeWindow = null;
        WindowsFormsHost? host = null;
        RdpActiveXHost? control = null;
        try
        {
            probeWindow = new Window
            {
                Owner = owner,
                Width = 4,
                Height = 4,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Opacity = 0,
                Left = owner.Left + 4,
                Top = owner.Top + 4,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            host = new WindowsFormsHost { Width = 2, Height = 2 };
            control = new RdpActiveXHost();
            host.Child = control;
            probeWindow.Content = host;
            probeWindow.Show();
            probeWindow.UpdateLayout();
            host.UpdateLayout();
            control.InitializeControl();
            return new EnvironmentCheck("Remote Desktop control activation", EnvironmentCheckStatus.Ready, "The local ActiveX control initialized successfully; no remote connection was attempted");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException or System.ComponentModel.Win32Exception or InvalidCastException)
        {
            DiagnosticLog.Write("RDP environment control initialization failed", ex);
            int hresult = ex.InnerException?.HResult ?? ex.HResult;
            return new EnvironmentCheck("Remote Desktop control activation", EnvironmentCheckStatus.Attention, $"Initialization failed ({ex.GetType().Name}, HRESULT 0x{hresult:X8}); see the redacted WayPoint log");
        }
        finally
        {
            try { control?.Dispose(); } catch (Exception ex) { DiagnosticLog.Write("RDP environment control cleanup failed", ex); }
            try { if (host is not null) host.Child = null; } catch (Exception ex) { DiagnosticLog.Write("RDP environment host cleanup failed", ex); }
            try { probeWindow?.Close(); } catch (Exception ex) { DiagnosticLog.Write("RDP environment probe window cleanup failed", ex); }
        }
    }
}
