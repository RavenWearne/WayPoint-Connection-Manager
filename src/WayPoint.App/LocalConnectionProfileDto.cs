namespace WayPoint.App;

/// <summary>Version-compatible local persistence shape, separate from live WPF/session state.</summary>
internal sealed class LocalConnectionProfileDto
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Protocol { get; init; } = "";
    public string Host { get; init; } = "";
    public int? Port { get; init; }
    public int? DefaultPort { get; init; }
    public string Username { get; init; } = "";
    public string HostKeyFingerprint { get; init; } = "";
    public string DefaultUsername { get; init; } = "";
    public RdpConnectionOptions? DefaultRdpOptions { get; init; }
    public SshConnectionOptions? DefaultSshOptions { get; init; }
    public bool InheritPort { get; init; } = true;
    public bool InheritUsername { get; init; } = true;
    public bool InheritSshOptions { get; init; } = true;
    public bool InheritRdpOptions { get; init; } = true;
    public bool InheritRdpDomain { get; init; }
    public bool InheritRdpDisplay { get; init; }
    public bool InheritRdpColorDepth { get; init; }
    public bool InheritRdpRedirection { get; init; }
    public bool InheritRdpGateway { get; init; }
    // Nullable to distinguish profiles written before the independent flags existed.
    public bool? InheritRdpAudioOutput { get; init; }
    public bool? InheritRdpMicrophone { get; init; }
    // Legacy all-audio inheritance flag retained for old local files.
    public bool InheritRdpAudio { get; init; }
    public bool InheritRdpSecurity { get; init; }
    public bool IsFavorite { get; init; }
    public string Notes { get; init; } = "";
    public RdpConnectionOptions RdpOptions { get; init; } = new();
    public SshConnectionOptions SshOptions { get; init; } = new();
    public List<LocalConnectionProfileDto> Children { get; init; } = [];

    internal static LocalConnectionProfileDto FromNode(ConnectionNode node) => new()
    {
        Id = node.Id,
        Name = node.Name,
        Protocol = node.Protocol,
        Host = node.Host,
        Port = node.Port,
        DefaultPort = node.DefaultPort,
        Username = node.Username,
        HostKeyFingerprint = node.HostKeyFingerprint,
        DefaultUsername = node.DefaultUsername,
        DefaultRdpOptions = node.DefaultRdpOptions,
        DefaultSshOptions = node.DefaultSshOptions,
        InheritPort = node.InheritPort,
        InheritUsername = node.InheritUsername,
        InheritSshOptions = node.InheritSshOptions,
        InheritRdpOptions = node.InheritRdpOptions,
        InheritRdpDomain = node.InheritRdpDomain,
        InheritRdpDisplay = node.InheritRdpDisplay,
        InheritRdpColorDepth = node.InheritRdpColorDepth,
        InheritRdpRedirection = node.InheritRdpRedirection,
        InheritRdpGateway = node.InheritRdpGateway,
        InheritRdpAudioOutput = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpAudioOutput,
        InheritRdpMicrophone = node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpMicrophone,
        InheritRdpAudio = (node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpAudioOutput) &&
            (node.InheritRdpOptions || node.InheritRdpAudio || node.InheritRdpMicrophone),
        InheritRdpSecurity = node.InheritRdpSecurity,
        IsFavorite = node.IsFavorite,
        Notes = node.Notes,
        RdpOptions = node.RdpOptions,
        SshOptions = node.SshOptions,
        Children = node.Children.Select(FromNode).ToList()
    };

    internal ConnectionNode ToNode()
    {
        if (Children is null) throw new InvalidDataException("The local connection profile has an invalid child collection.");
        bool inheritAudioOutput = InheritRdpAudioOutput ?? InheritRdpAudio;
        bool inheritMicrophone = InheritRdpMicrophone ?? InheritRdpAudio;
        var node = new ConnectionNode
        {
            Id = Id,
            Name = Name,
            Protocol = Protocol,
            Host = Host,
            Port = Port,
            DefaultPort = DefaultPort,
            Username = Username,
            HostKeyFingerprint = HostKeyFingerprint,
            DefaultUsername = DefaultUsername,
            DefaultRdpOptions = DefaultRdpOptions,
            DefaultSshOptions = DefaultSshOptions,
            InheritPort = InheritPort,
            InheritUsername = InheritUsername,
            InheritSshOptions = InheritSshOptions,
            InheritRdpOptions = InheritRdpOptions,
            InheritRdpDomain = InheritRdpDomain,
            InheritRdpDisplay = InheritRdpDisplay,
            InheritRdpColorDepth = InheritRdpColorDepth,
            InheritRdpRedirection = InheritRdpRedirection,
            InheritRdpGateway = InheritRdpGateway,
            InheritRdpAudio = inheritAudioOutput && inheritMicrophone,
            InheritRdpAudioOutput = inheritAudioOutput,
            InheritRdpMicrophone = inheritMicrophone,
            InheritRdpSecurity = InheritRdpSecurity,
            IsFavorite = IsFavorite,
            Notes = Notes,
            RdpOptions = RdpOptions,
            SshOptions = SshOptions
        };
        foreach (var child in Children) node.Children.Add(child.ToNode());
        return node;
    }
}
