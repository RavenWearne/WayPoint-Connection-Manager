using System.Net;

namespace WayPoint.App;

internal static class WebConnectionUriBuilder
{
    public static Uri Build(string protocol, string host, int port)
    {
        string scheme = protocol.Trim().ToUpperInvariant() switch
        {
            "HTTP" => Uri.UriSchemeHttp,
            "HTTPS" => Uri.UriSchemeHttps,
            _ => throw new ArgumentException("Only HTTP and HTTPS connections can be opened in a browser.", nameof(protocol))
        };

        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "The web connection port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("A website hostname is required.", nameof(host));

        string address = host.Trim();
        if (!address.Contains("://", StringComparison.Ordinal))
        {
            if (IPAddress.TryParse(address, out var ipAddress) && ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                address = $"[{address}]";
            address = $"{scheme}://{address}";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var parsed) ||
            (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(parsed.Scheme, scheme, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(parsed.Host))
            throw new ArgumentException($"Enter a valid {scheme.ToUpperInvariant()} hostname or URL.", nameof(host));
        if (!string.IsNullOrEmpty(parsed.UserInfo))
            throw new ArgumentException("Credentials cannot be embedded in a website URL. Use the website's sign-in page.", nameof(host));

        return new UriBuilder(parsed) { Port = port }.Uri;
    }
}
