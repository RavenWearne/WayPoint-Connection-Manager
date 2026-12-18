using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WayPoint.App;

/// <summary>
/// Runtime tab state for one protocol session. A session keeps only a display snapshot and its
/// originating workspace identity; it is not a connection-tree record and cannot be persisted as one.
/// </summary>
public sealed class ConnectionSession : INotifyPropertyChanged
{
    private bool isRdpDisconnected;
    private RdpActiveXHost? liveRdpControl;
    private VncSession? liveVncSession;
    private TelnetSession? liveTelnetSession;
    private object? nativeView;
    private bool isPreparingRdp;
    private string rdpPreparationMessage = "Starting remote desktop…";
    private string terminalOutput = "";
    private readonly TerminalOutputBuffer terminalOutputBuffer = new();
    private readonly SshTerminalOutputBuffer sshTerminalOutputBuffer = new();

    internal ConnectionSession(string name, string protocol, string host, Guid sourceConnectionId, string sourceWorkspaceIdentity)
    {
        Name = name;
        Protocol = protocol;
        Host = host;
        SourceConnectionId = sourceConnectionId;
        SourceWorkspaceIdentity = sourceWorkspaceIdentity;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));

    public Guid Id { get; } = Guid.NewGuid();
    internal SqlCachedRdpCredential? RdpCredentials { get; set; }
    public string Name { get; }
    public string Protocol { get; }
    public string Host { get; }
    public Guid SourceConnectionId { get; }
    public string SourceWorkspaceIdentity { get; }

    public bool IsLiveSsh => LiveSshSession?.IsConnected == true;
    public bool HasSshSession => LiveSshSession is not null;
    public bool IsSshSession => Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) || Protocol.Equals("SSH2", StringComparison.OrdinalIgnoreCase);
    public bool IsTelnetSession => Protocol.Equals("TELNET", StringComparison.OrdinalIgnoreCase);
    public bool IsSshDisconnected => HasSshSession && !IsLiveSsh;
    public bool IsLiveTelnet => LiveTelnetSession?.IsConnected == true;
    public bool HasTelnetSession => LiveTelnetSession is not null;
    public bool IsLiveVnc => LiveVncSession?.IsConnected == true;
    public bool HasVncSession => LiveVncSession is not null;
    public bool IsVncDisconnected => HasVncSession && !IsLiveVnc;
    public bool HasTerminalSession => HasSshSession || HasTelnetSession;
    public bool IsLiveTerminal => IsLiveSsh || IsLiveTelnet;
    public bool IsTerminalDisconnected => HasTerminalSession && !IsLiveTerminal;
    public string TerminalDisconnectedText => Protocol.Equals("TELNET", StringComparison.OrdinalIgnoreCase)
        ? "Telnet connection closed · reconnect to start a new session"
        : "SSH connection closed · reconnect to start a new session";
    public bool IsLiveRdp => LiveRdpControl is not null && !IsRdpDisconnected;
    public bool IsRdpDisconnected
    {
        get => isRdpDisconnected;
        set
        {
            if (isRdpDisconnected == value) return;
            isRdpDisconnected = value;
            Raise();
            Raise(nameof(IsLiveRdp));
            Raise(nameof(SessionStatus));
        }
    }
    public string SessionStatus => Protocol.ToUpperInvariant() switch
    {
        "RDP" => IsRdpDisconnected ? "Remote session disconnected · double-click to reconnect" : "Connected remote session",
        "VNC" => IsVncDisconnected ? "VNC session disconnected · double-click to reconnect" : "Connected VNC session",
        _ => IsRdpDisconnected ? "Remote session disconnected · double-click to reconnect" : "Connected remote session"
    };

    public RdpActiveXHost? LiveRdpControl
    {
        get => liveRdpControl;
        set
        {
            if (ReferenceEquals(liveRdpControl, value)) return;
            liveRdpControl = value;
            if (value is not null) IsRdpDisconnected = false;
            Raise();
            Raise(nameof(IsLiveRdp));
        }
    }
    public VncSession? LiveVncSession
    {
        get => liveVncSession;
        set
        {
            if (ReferenceEquals(liveVncSession, value)) return;
            liveVncSession = value;
            Raise();
            Raise(nameof(IsLiveVnc));
            Raise(nameof(HasVncSession));
            Raise(nameof(IsVncDisconnected));
            Raise(nameof(SessionStatus));
        }
    }
    public object? NativeView
    {
        get => nativeView;
        set { if (ReferenceEquals(nativeView, value)) return; nativeView = value; Raise(); }
    }
    public bool IsPreparingRdp
    {
        get => isPreparingRdp;
        set { if (isPreparingRdp == value) return; isPreparingRdp = value; Raise(); }
    }
    public string RdpPreparationMessage
    {
        get => rdpPreparationMessage;
        set { if (rdpPreparationMessage == value) return; rdpPreparationMessage = value; Raise(); }
    }
    public SshSession? LiveSshSession { get; set; }
    internal SshVirtualTerminalSession? SshTerminalSession { get; set; }
    public object? SshTerminal => SshTerminalSession;
    public TelnetSession? LiveTelnetSession
    {
        get => liveTelnetSession;
        set
        {
            if (ReferenceEquals(liveTelnetSession, value)) return;
            liveTelnetSession = value;
            Raise();
            Raise(nameof(IsLiveTelnet));
            Raise(nameof(HasTelnetSession));
            Raise(nameof(HasTerminalSession));
            Raise(nameof(IsLiveTerminal));
            Raise(nameof(IsTerminalDisconnected));
        }
    }
    public string TerminalOutput
    {
        get => terminalOutput;
        set
        {
            if (IsSshProtocol) { sshTerminalOutputBuffer.Replace(value); terminalOutput = sshTerminalOutputBuffer.Text; }
            else { terminalOutputBuffer.Replace(value); terminalOutput = terminalOutputBuffer.Text; }
            Raise();
        }
    }

    internal void AppendTerminalOutput(string text)
    {
        terminalOutput = IsSshProtocol ? sshTerminalOutputBuffer.Append(text) : AppendTelnetOutput(text);
        Raise(nameof(TerminalOutput));
    }

    private bool IsSshProtocol => Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) || Protocol.Equals("SSH2", StringComparison.OrdinalIgnoreCase);

    private string AppendTelnetOutput(string text)
    {
        terminalOutputBuffer.Append(text);
        return terminalOutputBuffer.Text;
    }
    internal void RefreshVncState()
    {
        Raise(nameof(IsLiveVnc));
        Raise(nameof(IsVncDisconnected));
        Raise(nameof(SessionStatus));
    }
    internal void RefreshSshState()
    {
        Raise(nameof(IsLiveSsh));
        Raise(nameof(HasSshSession));
        Raise(nameof(IsSshDisconnected));
        Raise(nameof(HasTerminalSession));
        Raise(nameof(IsLiveTerminal));
        Raise(nameof(IsTerminalDisconnected));
    }
    internal void RefreshTelnetState()
    {
        Raise(nameof(IsLiveTelnet));
        Raise(nameof(HasTelnetSession));
        Raise(nameof(HasTerminalSession));
        Raise(nameof(IsLiveTerminal));
        Raise(nameof(IsTerminalDisconnected));
    }
}
