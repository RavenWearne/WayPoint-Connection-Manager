using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WayPoint.App;

internal static class MultiMonitorRdpProfile
{
    internal static string Build(string host, int port, string username, string password, string? gatewayPassword, RdpConnectionOptions options, bool promptForCredentials = false)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535 || !options.IsValid())
            throw new ArgumentException("The RDP endpoint or profile is invalid.");
        // Every value written as an .rdp text field must be free of line breaks
        // and other control characters. Connection rows may come from a shared
        // SQL database; an injected newline here would add arbitrary profile
        // directives to the file passed to mstsc.exe.
        foreach (string field in new[] { host, username, options.Domain, options.GatewayHost, options.GatewayUsername, options.GatewayDomain })
            if (field.Any(char.IsControl)) throw new ArgumentException("The RDP profile contains a control character.");

        var address = host.Trim();
        if (address.Contains(':') && !address.StartsWith('[')) address = $"[{address}]";
        var login = username.Trim();
        if (login.Length > 0 && options.Domain.Length > 0 && !login.Contains('\\') && !login.Contains('@'))
            login = $"{options.Domain}\\{login}";

        var lines = new List<string>
        {
            $"full address:s:{address}:{port}",
            $"username:s:{login}",
            "screen mode id:i:2",
            "use multimon:i:1",
            $"prompt for credentials:i:{Convert.ToInt32(promptForCredentials)}",
            "promptcredentialonce:i:1",
            $"session bpp:i:{options.ColorDepth}",
            $"authentication level:i:{(int)options.ServerAuthenticationLevel}",
            $"enablecredsspsupport:i:{Convert.ToInt32(options.EnableNetworkLevelAuthentication)}",
            $"redirectclipboard:i:{Convert.ToInt32(options.RedirectClipboard)}",
            $"drivestoredirect:s:{(options.RedirectDrives ? "*" : "")}",
            $"redirectprinters:i:{Convert.ToInt32(options.RedirectPrinters)}",
            $"audiomode:i:{(int)options.AudioRedirection}",
            $"audiocapturemode:i:{Convert.ToInt32(options.RedirectMicrophone)}",
            $"gatewayusagemethod:i:{(int)options.GatewayUsage}",
            $"gatewayprofileusagemethod:i:{Convert.ToInt32(options.GatewayUsage != RdpGatewayUsageMethod.Default)}"
        };
        if (options.GatewayUsage is RdpGatewayUsageMethod.Always or RdpGatewayUsageMethod.Detect)
        {
            lines.Add($"gatewayhostname:s:{options.GatewayHost}");
            lines.Add($"gatewaycredentialssource:i:{(int)options.GatewayAuthentication}");
            lines.Remove("promptcredentialonce:i:1");
            lines.Add($"promptcredentialonce:i:{Convert.ToInt32(options.UseConnectionCredentials)}");
            string gatewayUsername = options.UseConnectionCredentials ? login : options.GatewayUsername.Trim();
            if (!options.UseConnectionCredentials && !string.IsNullOrWhiteSpace(gatewayUsername) && !string.IsNullOrWhiteSpace(options.GatewayDomain) &&
                !gatewayUsername.Contains('\\') && !gatewayUsername.Contains('@'))
                gatewayUsername = $"{options.GatewayDomain.Trim()}\\{gatewayUsername}";
            if (!string.IsNullOrWhiteSpace(gatewayUsername)) lines.Add($"gatewayusername:s:{gatewayUsername}");
        }
        if (!string.IsNullOrEmpty(password)) lines.Add($"password 51:b:{ProtectPassword(password)}");
        if (!string.IsNullOrEmpty(gatewayPassword) && !options.UseConnectionCredentials)
            lines.Add($"gatewaypassword 51:b:{ProtectPassword(gatewayPassword)}");
        return string.Join("\r\n", lines) + "\r\n";
    }

    internal static string BuildForExport(string host, int port, string username, RdpConnectionOptions options) =>
        Build(host, port, username, password: "", gatewayPassword: null, options: options, promptForCredentials: true);

    private static string ProtectPassword(string password)
    {
        byte[] clearBytes = Encoding.Unicode.GetBytes(password);
        var input = new DataBlob { Size = clearBytes.Length, Data = Marshal.AllocHGlobal(clearBytes.Length) };
        try
        {
            Marshal.Copy(clearBytes, 0, input.Data, clearBytes.Length);
            if (!CryptProtectData(ref input, "WayPoint RDP session", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Windows could not protect the RDP credential.");
            try
            {
                var protectedBytes = new byte[output.Size];
                Marshal.Copy(output.Data, protectedBytes, 0, protectedBytes.Length);
                // RDP's :b: fields are hexadecimal bytes, not Base64. MSTSC
                // rejects the connection file before connecting otherwise.
                return Convert.ToHexString(protectedBytes);
            }
            finally { LocalFree(output.Data); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
            Marshal.Copy(new byte[clearBytes.Length], 0, input.Data, clearBytes.Length);
            Marshal.FreeHGlobal(input.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { internal int Size; internal IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    internal static ProcessStartInfo StartInfo(string profilePath)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe")) { UseShellExecute = false };
        info.ArgumentList.Add(profilePath);
        info.ArgumentList.Add("/multimon");
        info.ArgumentList.Add("/f");
        return info;
    }

    internal static (Process Client, string Path) Launch(string profile)
    {
        string path = Path.Combine(Path.GetTempPath(), $"WayPoint-{Guid.NewGuid():N}.rdp");
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(file, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            writer.Write(profile);
        }
        catch { Delete(path); throw; }
        try { return (Process.Start(StartInfo(path)) ?? throw new InvalidOperationException("Windows Remote Desktop could not start."), path); }
        catch { Delete(path); throw; }
    }

    internal static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { DiagnosticLog.Write("Temporary Remote Desktop profile cleanup failed", ex); }
    }

    internal static async Task<bool> RetireUntrackedProcessAsync(Process client, string profilePath,
        TimeSpan gracefulTimeout, TimeSpan terminationTimeout)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(profilePath);
        if (gracefulTimeout <= TimeSpan.Zero || terminationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(gracefulTimeout), "Process retirement timeouts must be positive.");

        try
        {
            if (!client.HasExited)
            {
                try { client.CloseMainWindow(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception ex) { DiagnosticLog.Write("Untracked RDP client refused graceful close", ex); }
                using var gracefulExit = new CancellationTokenSource(gracefulTimeout);
                try { await client.WaitForExitAsync(gracefulExit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (gracefulExit.IsCancellationRequested && !client.HasExited)
                {
                    try { client.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception ex) { DiagnosticLog.Write("Untracked RDP client could not be terminated", ex); }
                    using var killWait = new CancellationTokenSource(terminationTimeout);
                    try { await client.WaitForExitAsync(killWait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (killWait.IsCancellationRequested && !client.HasExited) { }
                }
            }
            return client.HasExited;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("Untracked RDP client cleanup encountered an error", ex);
            try { if (!client.HasExited) client.Kill(entireProcessTree: true); }
            catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException)
            { DiagnosticLog.Write("Untracked RDP client could not be forcefully stopped", killError); }
            try
            {
                using var finalWait = new CancellationTokenSource(terminationTimeout);
                await client.WaitForExitAsync(finalWait.Token).ConfigureAwait(false);
            }
            catch (Exception waitError) when (waitError is OperationCanceledException or InvalidOperationException or ObjectDisposedException)
            { DiagnosticLog.Write("Untracked RDP client cleanup could not confirm process exit", waitError); }
            return client.HasExited;
        }
        finally
        {
            Delete(profilePath);
            client.Dispose();
        }
    }
}
