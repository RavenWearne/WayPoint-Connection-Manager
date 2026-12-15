namespace WayPoint.App;

/// <summary>Write-only credential values kept separate from connection profile snapshots.</summary>
internal sealed record SqlCredentialWriteInput(
    string? Password,
    string? GatewayPassword,
    bool UpdatePassword = false,
    bool UpdateGatewayPassword = false)
{
    internal static SqlCredentialWriteInput Empty { get; } = new(null, null);
}
