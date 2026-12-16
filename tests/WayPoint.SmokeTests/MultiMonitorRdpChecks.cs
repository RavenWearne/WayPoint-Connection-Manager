using System.IO;
using WayPoint.App;

internal static class MultiMonitorRdpChecks
{
    internal static void Run()
    {
        string fixtureHost = "waypoint-handoff-" + Guid.NewGuid().ToString("N") + ".example.test";
        using (var first = WindowsCredentialStore.LeaseRdpCredential(fixtureHost, "fixture-user", "synthetic-password"))
        {
            using (var second = WindowsCredentialStore.LeaseRdpCredential(fixtureHost, "fixture-user", "synthetic-password")) { }
            bool conflictRejected = false;
            try { using var conflict = WindowsCredentialStore.LeaseRdpCredential(fixtureHost, "other-user", "other-synthetic-password"); }
            catch (InvalidOperationException) { conflictRejected = true; }
            if (!conflictRejected) throw new Exception("Disposing one RDP lease released another active session's credential.");
        }
        using (var replacement = WindowsCredentialStore.LeaseRdpCredential(fixtureHost, "other-user", "other-synthetic-password")) { }
        var options = new RdpConnectionOptions(Domain: "LAB", DesktopWidth: 800, DesktopHeight: 600,
            SmartSizing: true, RedirectClipboard: false, GatewayHost: "gateway.example.test",
            GatewayUsage: RdpGatewayUsageMethod.Always, UseConnectionCredentials: false);
        var profile = MultiMonitorRdpProfile.Build("2001:db8::1", 3390, "tester", "", null, options);
        var lines = profile.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var setting in new[] { "screen mode id:i:2", "use multimon:i:1", "full address:s:[2001:db8::1]:3390",
            @"username:s:LAB\tester", "redirectclipboard:i:0", "gatewayhostname:s:gateway.example.test",
            "gatewayusagemethod:i:1", "promptcredentialonce:i:0" })
            if (!lines.Contains(setting)) throw new Exception($"Missing RDP setting {setting}.");
        foreach (var key in new[] { "desktopwidth", "desktopheight", "selectedmonitors", "winposstr", "span monitors", "password" })
            if (lines.Any(line => line.StartsWith(key, StringComparison.OrdinalIgnoreCase))) throw new Exception($"Unexpected RDP setting {key}.");
        var info = MultiMonitorRdpProfile.StartInfo(@"C:\Directory with spaces\launch.rdp");
        if (info.FileName != Path.Combine(Environment.SystemDirectory, "mstsc.exe") || info.UseShellExecute ||
            !info.ArgumentList.SequenceEqual(new[] { @"C:\Directory with spaces\launch.rdp", "/multimon", "/f" }))
            throw new Exception("Multi-monitor launch must use the Windows client and a separate profile argument.");
        try
        {
            MultiMonitorRdpProfile.Build("test.example.test", 3389, "u\r\nuse multimon:i:0", "", null, options);
            throw new Exception("Injected RDP settings were accepted.");
        }
        catch (ArgumentException) { }
    }
}
