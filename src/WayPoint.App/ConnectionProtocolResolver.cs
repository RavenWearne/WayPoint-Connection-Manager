namespace WayPoint.App;

internal enum ConnectionProtocolKind
{
    Unsupported,
    Rdp,
    Ssh,
    Vnc,
    Telnet,
    Web
}

/// <summary>Maps stored protocol names to the protocol handlers WayPoint provides.</summary>
internal static class ConnectionProtocolResolver
{
    public static ConnectionProtocolKind Resolve(string? protocol) => protocol?.Trim().ToUpperInvariant() switch
    {
        "RDP" => ConnectionProtocolKind.Rdp,
        "SSH" or "SSH2" => ConnectionProtocolKind.Ssh,
        "VNC" => ConnectionProtocolKind.Vnc,
        "TELNET" => ConnectionProtocolKind.Telnet,
        "HTTP" or "HTTPS" => ConnectionProtocolKind.Web,
        _ => ConnectionProtocolKind.Unsupported
    };
}
