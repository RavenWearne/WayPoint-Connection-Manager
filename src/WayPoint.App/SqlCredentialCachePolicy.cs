namespace WayPoint.App;

internal sealed record SqlCredentialSource(
    string Protocol,
    string Host,
    int Port,
    string Username,
    string? Password,
    string? GatewayPassword,
    RdpConnectionOptions RdpOptions);

internal static class SqlCredentialCachePolicy
{
    internal static bool ShouldRetain(SqlCredentialSource? previous, SqlCredentialSource? current) =>
        previous is not null && previous == current;
}
