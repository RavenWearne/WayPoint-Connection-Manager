using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace WayPoint.App;

public partial class MainWindow
{
    private sealed record RdpExportCredentials(string Username, string Password, string GatewayUsername, string? GatewayPassword);

    private void ExportRdpAndLoginDetails(Guid connectionId)
    {
        if (viewModel.FindById(connectionId) is not { IsFolder: false } node ||
            ConnectionProtocolResolver.Resolve(node.Protocol) != ConnectionProtocolKind.Rdp) return;

        var effective = viewModel.GetEffectiveSettings(node.Id);
        if (effective is null) return;
        int port = effective.Port is >= 1 and <= 65535 ? effective.Port : 3389;
        var options = viewModel.GetEffectiveRdpOptions(node.Id) ?? node.RdpOptions;
        var session = viewModel.FindSessionForConnection(node.Id);
        bool hasCached = sqlCredentials.TryGetRdp(node, out var cached);
        var saved = ReadSavedCredential(node, port);
        var stored = GetSqlStoredCredentials(node);
        string username = session?.RdpCredentials?.Username ?? (hasCached ? cached.Username : null) ??
            saved?.Username ?? effective.Username ?? node.Username;
        string password = session?.RdpCredentials?.Password ?? (hasCached ? cached.Password : null) ??
            saved?.Password ?? stored?.Password ?? "";
        string gatewayUsername = options.UseConnectionCredentials
            ? FormatRdpUserName(username, options.Domain)
            : FormatRdpUserName(options.GatewayUsername, options.GatewayDomain);
        bool separateGatewayPassword = (options.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect) &&
            options.GatewayAuthentication == RdpGatewayAuthentication.Password && !options.UseConnectionCredentials;
        string? gatewayPassword = session?.RdpCredentials?.GatewayPassword ?? (hasCached ? cached.GatewayPassword : null) ??
            stored?.GatewayPassword ?? saved?.GatewayPassword ?? viewModel.GetTransientGatewayPassword(node.Id);

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) ||
            (separateGatewayPassword && (string.IsNullOrWhiteSpace(gatewayUsername) || string.IsNullOrEmpty(gatewayPassword))))
        {
            var entered = PromptRdpExportCredentials(node, username, password, gatewayUsername, gatewayPassword, separateGatewayPassword);
            if (entered is null) return;
            username = entered.Username;
            password = entered.Password;
            gatewayUsername = entered.GatewayUsername;
            gatewayPassword = entered.GatewayPassword;
        }

        if (WayPointMessageDialog.Show(this,
                "This ZIP contains a Login Details.txt file with the RDP password in plain text. Anyone who can open the ZIP can read it. Save it only in a trusted location and delete it when it is no longer needed. Continue with the export?",
                "Export sensitive RDP details", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        string safeName = SafeExportName(node.Name);
        var dialog = new SaveFileDialog
        {
            Title = "Save RDP connection and login details",
            FileName = $"{safeName} - RDP Login.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            Filter = "ZIP archive (*.zip)|*.zip",
            CheckPathExists = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;

        string profile;
        byte[] archiveBytes;
        try
        {
            var exportOptions = !options.UseConnectionCredentials && separateGatewayPassword
                ? options with { GatewayUsername = gatewayUsername }
                : options;
            profile = MultiMonitorRdpProfile.BuildForExport(effective.Host, port, username, exportOptions);
            if (profile.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Any(line =>
                    line.StartsWith("password 51:b:", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("gatewaypassword 51:b:", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The exported RDP profile unexpectedly contains a password.");
            string loginDetails = BuildRdpLoginDetails(node, effective.Host, port, username, password, gatewayUsername, gatewayPassword, options, separateGatewayPassword);
            archiveBytes = CreateRdpExportZip(safeName, profile, loginDetails);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("RDP credential export could not be prepared", ex);
            WayPointMessageDialog.Show(this, "WayPoint could not prepare the RDP export. Check the connection's host, port and RDP settings, then try again.", "RDP export failed", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string? temporaryPath = null;
        try
        {
            string destination = Path.GetFullPath(dialog.FileName);
            string directory = Path.GetDirectoryName(destination) ?? throw new IOException("The selected export folder could not be resolved.");
            temporaryPath = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(archiveBytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, destination, overwrite: true);
            temporaryPath = null;
            WayPointMessageDialog.Show(this, $"The RDP file and login details were saved to:\n{destination}", "RDP export complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            DiagnosticLog.Write("RDP credential export could not be saved", ex);
            WayPointMessageDialog.Show(this, "WayPoint could not save the ZIP file to that location. Choose another folder and try again.", "RDP export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { DiagnosticLog.Write("Temporary RDP export cleanup failed", ex); }
            }
            CryptographicOperations.ZeroMemory(archiveBytes);
        }
    }

    private RdpExportCredentials? PromptRdpExportCredentials(ConnectionNode node, string username, string password,
        string gatewayUsername, string? gatewayPassword, bool separateGatewayPassword)
    {
        var dialog = new Window
        {
            Title = "Complete RDP login details",
            Owner = this,
            Width = 500,
            Height = separateGatewayPassword ? 460 : 390,
            MinWidth = 470,
            MinHeight = separateGatewayPassword ? 440 : 370,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.CanResize
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "PanelBrush");
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = $"Enter any missing credentials for {node.Name}. These values are used only to build the ZIP and are not saved to WayPoint.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });

        panel.Children.Add(new TextBlock { Text = "Username" });
        var usernameBox = new TextBox { Text = username, Margin = new Thickness(0, 3, 0, 9), Padding = new Thickness(4) };
        AutomationProperties.SetName(usernameBox, "RDP username");
        panel.Children.Add(usernameBox);
        panel.Children.Add(new TextBlock { Text = "Password" });
        var passwordBox = new PasswordBox { Password = password, Margin = new Thickness(0, 3, 0, 10), Padding = new Thickness(4) };
        AutomationProperties.SetName(passwordBox, "RDP password");
        panel.Children.Add(passwordBox);

        TextBox? gatewayUsernameBox = null;
        PasswordBox? gatewayPasswordBox = null;
        if (separateGatewayPassword)
        {
            panel.Children.Add(new TextBlock { Text = "RD Gateway username" });
            gatewayUsernameBox = new TextBox { Text = gatewayUsername, Margin = new Thickness(0, 3, 0, 9), Padding = new Thickness(4) };
            AutomationProperties.SetName(gatewayUsernameBox, "RD Gateway username");
            panel.Children.Add(gatewayUsernameBox);
            panel.Children.Add(new TextBlock { Text = "RD Gateway password" });
            gatewayPasswordBox = new PasswordBox { Password = gatewayPassword ?? "", Margin = new Thickness(0, 3, 0, 10), Padding = new Thickness(4) };
            AutomationProperties.SetName(gatewayPasswordBox, "RD Gateway password");
            panel.Children.Add(gatewayPasswordBox);
        }

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, MinHeight = 34, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var continueButton = new Button { Content = "Continue", MinWidth = 100, MinHeight = 34, IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        RdpExportCredentials? result = null;
        continueButton.Click += (_, _) =>
        {
            string resolvedUsername = usernameBox.Text.Trim();
            string resolvedPassword = passwordBox.Password;
            string resolvedGatewayUsername = gatewayUsernameBox?.Text.Trim() ?? gatewayUsername;
            string? resolvedGatewayPassword = gatewayPasswordBox?.Password ?? gatewayPassword;
            if (string.IsNullOrWhiteSpace(resolvedUsername) || string.IsNullOrEmpty(resolvedPassword) ||
                (separateGatewayPassword && (string.IsNullOrWhiteSpace(resolvedGatewayUsername) || string.IsNullOrEmpty(resolvedGatewayPassword))))
            {
                WayPointMessageDialog.Show(dialog, "Enter the RDP username and password" + (separateGatewayPassword ? " and the separate RD Gateway username and password." : "."), "Login details required", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            result = new(resolvedUsername, resolvedPassword, resolvedGatewayUsername, resolvedGatewayPassword);
            passwordBox.Clear();
            gatewayPasswordBox?.Clear();
            dialog.DialogResult = true;
        };
        cancel.Click += (_, _) => dialog.Close();
        actions.Children.Add(cancel);
        actions.Children.Add(continueButton);
        panel.Children.Add(actions);
        dialog.Content = panel;
        dialog.Closed += (_, _) => { passwordBox.Clear(); gatewayPasswordBox?.Clear(); };
        ApplyDialogFrame(dialog);
        dialog.ShowDialog();
        return result;
    }

    private static byte[] CreateRdpExportZip(string name, string profile, string loginDetails)
    {
        using var output = new MemoryStream();
        try
        {
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                var rdpEntry = archive.CreateEntry($"{name}.rdp", CompressionLevel.Optimal);
                using (var stream = rdpEntry.Open())
                {
                    byte[] preamble = Encoding.Unicode.GetPreamble();
                    byte[] bytes = Encoding.Unicode.GetBytes(profile);
                    stream.Write(preamble);
                    stream.Write(bytes);
                    CryptographicOperations.ZeroMemory(bytes);
                }
                var detailsEntry = archive.CreateEntry($"{name} - Login Details.txt", CompressionLevel.Optimal);
                using var details = detailsEntry.Open();
                byte[] detailsBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(loginDetails);
                try { details.Write(detailsBytes); }
                finally { CryptographicOperations.ZeroMemory(detailsBytes); }
            }
            byte[] result = output.ToArray();
            if (output.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan());
            return result;
        }
        finally
        {
            if (output.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan());
        }
    }

    private static string BuildRdpLoginDetails(ConnectionNode node, string host, int port, string username, string password,
        string gatewayUsername, string? gatewayPassword, RdpConnectionOptions options, bool separateGatewayPassword)
    {
        var text = new StringBuilder()
            .AppendLine("WayPoint RDP login details")
            .AppendLine("WARNING: This file contains plain-text credentials. Keep the ZIP private and delete it when no longer needed.")
            .AppendLine()
            .AppendLine($"Connection: {EscapeCredentialLine(node.Name)}")
            .AppendLine($"Host: {EscapeCredentialLine(host)}")
            .AppendLine($"Port: {port}")
            .AppendLine($"Username: {EscapeCredentialLine(FormatRdpUserName(username, options.Domain))}")
            .AppendLine($"Password: {EscapeCredentialLine(password)}");
        if (options.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect)
        {
            text.AppendLine($"RD Gateway: {EscapeCredentialLine(options.GatewayHost)}")
                .AppendLine($"RD Gateway username: {EscapeCredentialLine(gatewayUsername)}");
            if (separateGatewayPassword && !string.IsNullOrEmpty(gatewayPassword))
                text.AppendLine($"RD Gateway password: {EscapeCredentialLine(gatewayPassword)}");
            else if (!separateGatewayPassword && options.UseConnectionCredentials)
                text.AppendLine("RD Gateway credentials: Same as the RDP username and password");
        }
        return text.ToString();
    }

    private static string FormatRdpUserName(string username, string domain)
    {
        string account = username.Trim();
        string accountDomain = domain.Trim();
        return account.Length > 0 && accountDomain.Length > 0 && !account.Contains('\\') && !account.Contains('@')
            ? $"{accountDomain}\\{account}"
            : account;
    }

    private static string EscapeCredentialLine(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal);

    private static string SafeExportName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var cleaned = new string(value.Where(character => !char.IsControl(character) && !invalid.Contains(character) && character is not '/' and not '\\').ToArray()).Trim().TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) ? "WayPoint RDP Connection" : cleaned;
    }
}
