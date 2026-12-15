namespace WayPoint.App;

/// <summary>Validation and normalization rules for pinned SSH SHA-256 fingerprints.</summary>
public static class SshHostKeyFingerprint
{
    public static bool IsValid(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var normalized = Normalize(value);
        return normalized.Length == 64 && normalized.All(Uri.IsHexDigit);
    }

    public static string Normalize(string value) => value
        .Replace(":", "", StringComparison.Ordinal)
        .Replace(" ", "", StringComparison.Ordinal)
        .ToUpperInvariant();
}
