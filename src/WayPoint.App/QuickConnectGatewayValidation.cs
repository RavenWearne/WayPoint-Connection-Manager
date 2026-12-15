namespace WayPoint.App;

/// <summary>Validation rules for optional RD Gateway fields in Quick Connect.</summary>
internal static class QuickConnectGatewayValidation
{
    /// <summary>
    /// Returns true when a Quick Connect RDP entry contains gateway identity
    /// data but no gateway host, in which case the dialog must reject it rather
    /// than silently dropping the entered values.
    /// </summary>
    internal static bool HasGatewayDetailsWithoutHost(
        bool isRdp,
        string? gatewayHost,
        string? gatewayUsername,
        string? gatewayDomain,
        string? gatewayPassword) =>
        isRdp &&
        string.IsNullOrWhiteSpace(gatewayHost) &&
        (!string.IsNullOrWhiteSpace(gatewayUsername) ||
         !string.IsNullOrWhiteSpace(gatewayDomain) ||
         !string.IsNullOrWhiteSpace(gatewayPassword));
}
