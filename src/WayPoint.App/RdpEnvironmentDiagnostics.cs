using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WayPoint.App;

internal enum EnvironmentCheckStatus
{
    Ready,
    Attention
}

internal sealed record EnvironmentCheck(string Name, EnvironmentCheckStatus Status, string Detail);

internal sealed record RdpEnvironmentSnapshot(
    string Windows,
    string Runtime,
    string ProcessArchitecture,
    string OperatingSystemArchitecture,
    IReadOnlyList<EnvironmentCheck> Checks)
{
    public string ToSafeReport()
    {
        var lines = new List<string>
        {
            "WayPoint Remote Desktop environment check",
            $"Windows: {Windows}",
            $".NET runtime: {Runtime}",
            $"Process architecture: {ProcessArchitecture}",
            $"Operating system architecture: {OperatingSystemArchitecture}"
        };
        lines.AddRange(Checks.Select(check => $"{check.Status}: {check.Name} — {check.Detail}"));
        lines.Add("No host names, user names, credentials, or connection profiles are included.");
        return string.Join(Environment.NewLine, lines);
    }
}

internal static class RdpEnvironmentDiagnostics
{
    private const string RdpClientClsid = "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}";

    public static RdpEnvironmentSnapshot Inspect()
    {
        var checks = new List<EnvironmentCheck>();
        var registration = InspectRdpRegistration();
        checks.Add(registration);

        checks.Add(new EnvironmentCheck(
            "Remote Desktop interop metadata",
            EnvironmentCheckStatus.Ready,
            "Windows Remote Desktop COM interfaces are embedded in WayPoint"));

        var windowsFormsHostAvailable = Type.GetType("System.Windows.Forms.Integration.WindowsFormsHost, WindowsFormsIntegration", throwOnError: false) is not null;
        checks.Add(new EnvironmentCheck(
            "WPF and Windows Forms hosting",
            windowsFormsHostAvailable ? EnvironmentCheckStatus.Ready : EnvironmentCheckStatus.Attention,
            windowsFormsHostAvailable ? "WindowsFormsHost is available" : "WindowsFormsHost could not be loaded"));

        return new RdpEnvironmentSnapshot(
            Environment.OSVersion.VersionString,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeInformation.OSArchitecture.ToString(),
            checks);
    }

    public static EnvironmentCheck InspectRdpRegistration()
    {
        try
        {
            var view = Environment.Is64BitProcess ? RegistryView.Registry64 : RegistryView.Registry32;
            using var classes = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            using var serverKey = classes.OpenSubKey($"CLSID\\{RdpClientClsid}\\InprocServer32");
            var rawPath = serverKey?.GetValue(null) as string;
            var serverPath = string.IsNullOrWhiteSpace(rawPath)
                ? null
                : Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
            if (serverPath is null)
                return new EnvironmentCheck("Remote Desktop ActiveX registration", EnvironmentCheckStatus.Attention, "The class is not registered for this process architecture");

            if (!File.Exists(serverPath))
                return new EnvironmentCheck("Remote Desktop ActiveX registration", EnvironmentCheckStatus.Attention, "The registered control file is missing");

            var version = FileVersionInfo.GetVersionInfo(serverPath).FileVersion;
            var detail = string.IsNullOrWhiteSpace(version) ? "Registered control file is present" : $"Registered control file is present; version {version}";
            return new EnvironmentCheck("Remote Desktop ActiveX registration", EnvironmentCheckStatus.Ready, detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return new EnvironmentCheck("Remote Desktop ActiveX registration", EnvironmentCheckStatus.Attention, $"Registry check failed ({ex.GetType().Name}, HRESULT 0x{ex.HResult:X8})");
        }
    }
}
