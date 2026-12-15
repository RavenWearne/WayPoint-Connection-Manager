using System.Text.Json;

namespace WayPoint.App;

// Non-secret protocol settings stored with the same rowversion and archive as the connection.
internal sealed record SqlExtraOptions(string HostKeyFingerprint, SshConnectionOptions SshOptions,
    SshConnectionOptions? DefaultSshOptions, bool InheritSshOptions, bool UseMultipleMonitors,
    RdpGatewayAuthentication GatewayAuthentication, RdpGatewayUsageMethod GatewayUsage,
    int Version = 0, RdpConnectionOptions? RdpOptions = null, RdpConnectionOptions? DefaultRdpOptions = null,
    bool InheritRdpOptions = true)
{
    public static string Serialize(ConnectionNode node)
    {
        var rdp = node.IsFolder ? node.DefaultRdpOptions ?? node.RdpOptions : node.RdpOptions;
        return JsonSerializer.Serialize(new SqlExtraOptions(node.HostKeyFingerprint, node.SshOptions,
            node.DefaultSshOptions, node.InheritSshOptions, rdp.UseMultipleMonitors, rdp.GatewayAuthentication, rdp.GatewayUsage,
            Version: 1, RdpOptions: node.RdpOptions, DefaultRdpOptions: node.DefaultRdpOptions, InheritRdpOptions: node.InheritRdpOptions));
    }

    public static void Apply(ConnectionNode node, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        if (json.Length > 32768) throw new System.IO.InvalidDataException("SQL protocol settings exceed the supported size.");
        SqlExtraOptions value;
        try { value = JsonSerializer.Deserialize<SqlExtraOptions>(json) ?? throw new JsonException(); }
        catch (JsonException ex) { throw new System.IO.InvalidDataException("SQL protocol settings are invalid.", ex); }
        if (value.SshOptions is null || !value.SshOptions.IsValid() || value.DefaultSshOptions is { } defaults && !defaults.IsValid() ||
            !Enum.IsDefined(value.GatewayAuthentication) || !Enum.IsDefined(value.GatewayUsage) ||
            value.Version is < 0 or > 1 || value.RdpOptions is { } rdpOptions && !rdpOptions.IsValid() ||
            value.DefaultRdpOptions is { } defaultRdpOptions && !defaultRdpOptions.IsValid() ||
            value.HostKeyFingerprint is null || value.HostKeyFingerprint.Length > 256 ||
            value.HostKeyFingerprint.Length > 0 && !SshHostKeyFingerprint.IsValid(value.HostKeyFingerprint))
            throw new System.IO.InvalidDataException("SQL protocol settings failed validation.");
        node.HostKeyFingerprint = value.HostKeyFingerprint;
        node.SshOptions = value.SshOptions; node.DefaultSshOptions = value.DefaultSshOptions; node.InheritSshOptions = value.InheritSshOptions;
        if (value.Version == 1 && value.RdpOptions is not null)
        {
            node.RdpOptions = value.RdpOptions;
            node.DefaultRdpOptions = value.DefaultRdpOptions;
            node.InheritRdpOptions = value.InheritRdpOptions;
        }
        else
        {
            node.RdpOptions = node.RdpOptions with { UseMultipleMonitors = value.UseMultipleMonitors, GatewayAuthentication = value.GatewayAuthentication, GatewayUsage = value.GatewayUsage };
            if (node.DefaultRdpOptions is not null) node.DefaultRdpOptions = node.RdpOptions;
        }
    }
}
