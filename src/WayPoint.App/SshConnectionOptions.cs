namespace WayPoint.App;

/// <summary>Non-secret SSH transport and interactive terminal defaults for a connection.</summary>
public sealed record SshConnectionOptions(
    int ConnectionTimeoutSeconds = 30,
    int KeepAliveIntervalSeconds = 30,
    string TerminalType = "xterm-256color",
    int TerminalColumns = 120,
    int TerminalRows = 40)
{
    public bool IsValid() =>
        ConnectionTimeoutSeconds is >= 1 and <= 300 &&
        KeepAliveIntervalSeconds is >= 0 and <= 3600 &&
        TerminalType is { Length: > 0 and <= 64 } &&
        TerminalType.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '+') &&
        TerminalColumns is >= 20 and <= 500 &&
        TerminalRows is >= 10 and <= 300;
}
