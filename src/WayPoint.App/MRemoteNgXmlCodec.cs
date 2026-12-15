using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace WayPoint.App;

/// <summary>Imports the non-secret subset of mRemoteNG confCons XML without extracting credential attributes.</summary>
public static class MRemoteNgXmlCodec
{
    private const long MaximumCharacters = 20 * 1024 * 1024;
    private const int MaximumNodes = 50_000;
    private const int MaximumDepth = 64;

    public static IReadOnlyList<ConnectionNode> Import(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumCharacters,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        });
        var document = XDocument.Load(reader, LoadOptions.None);
        var root = document.Root;
        if (root is null || !root.Name.LocalName.Equals("Connections", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("This XML file is not an mRemoteNG connections document.");
        if (bool.TryParse(Attribute(root, "FullFileEncryption"), out var fullFileEncryption) && fullFileEncryption)
            throw new InvalidDataException("Fully encrypted mRemoteNG files cannot be imported. Export the connections from mRemoteNG as readable XML first.");

        int count = 0;
        var nodes = root.Elements().Where(element => element.Name.LocalName == "Node")
            .Select(element => ParseNode(element, null, 1, ref count)).ToArray();
        if (count > MaximumNodes) throw new InvalidDataException("The mRemoteNG file exceeds the safe item limit.");
        return nodes;
    }

    private static ConnectionNode ParseNode(XElement element, ConnectionNode? parent, int depth, ref int count)
    {
        if (++count > MaximumNodes || depth > MaximumDepth)
            throw new InvalidDataException("The mRemoteNG file exceeds the safe hierarchy limits.");
        var name = Attribute(element, "Name");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256)
            throw new InvalidDataException("An mRemoteNG item has a missing or overlong name.");
        var type = Attribute(element, "Type");
        var isFolder = type.Equals("Container", StringComparison.OrdinalIgnoreCase) ||
            element.Elements().Any(child => child.Name.LocalName == "Node");
        var rdp = ReadRdpOptions(element, parent?.DefaultRdpOptions);
        if (isFolder)
        {
            bool inheritPort = Inherited(element, "Port");
            bool inheritUsername = Inherited(element, "Username");
            int? configuredPort = ParsePort(Attribute(element, "Port"));
            var folder = new ConnectionNode
            {
                Name = name,
                Protocol = "Folder",
                DefaultPort = inheritPort ? null : configuredPort,
                DefaultUsername = inheritUsername ? "" : Attribute(element, "Username"),
                InheritPort = inheritPort,
                InheritUsername = inheritUsername,
                DefaultRdpOptions = rdp,
                IsExpanded = bool.TryParse(Attribute(element, "Expanded"), out var expanded) && expanded
            };
            foreach (var child in element.Elements().Where(child => child.Name.LocalName == "Node"))
                folder.Children.Add(ParseNode(child, folder, depth + 1, ref count));
            return folder;
        }

        var protocol = NormalizeProtocol(Attribute(element, "Protocol"));
        int? configuredConnectionPort = ParsePort(Attribute(element, "Port"));
        bool inheritDomain = Inherited(element, "Domain");
        bool inheritDisplay = Inherited(element, "Resolution");
        bool inheritColor = Inherited(element, "Colors");
        bool inheritRedirection = Inherited(element, "RedirectDiskDrives") && Inherited(element, "RedirectPrinters");
        bool inheritGateway = Inherited(element, "RDGatewayUsageMethod") && Inherited(element, "RDGatewayHostname") &&
            Inherited(element, "RDGatewayUseConnectionCredentials") && Inherited(element, "RDGatewayUsername") && Inherited(element, "RDGatewayDomain");
        bool inheritSecurity = Inherited(element, "UseCredSsp") && Inherited(element, "RDPAuthenticationLevel");
        return new ConnectionNode
        {
            Name = name,
            Protocol = protocol,
            Host = Attribute(element, "Hostname"),
            Port = Inherited(element, "Port") ? null : configuredConnectionPort,
            Username = Inherited(element, "Username") ? "" : Attribute(element, "Username"),
            Notes = Attribute(element, "Descr"),
            InheritPort = Inherited(element, "Port"),
            InheritUsername = Inherited(element, "Username"),
            InheritRdpDomain = protocol == "RDP" && inheritDomain,
            InheritRdpDisplay = protocol == "RDP" && inheritDisplay,
            InheritRdpColorDepth = protocol == "RDP" && inheritColor,
            InheritRdpRedirection = protocol == "RDP" && inheritRedirection,
            InheritRdpGateway = protocol == "RDP" && inheritGateway,
            InheritRdpAudio = false,
            InheritRdpAudioOutput = protocol == "RDP" && Inherited(element, "RedirectSound"),
            InheritRdpMicrophone = protocol == "RDP" && Inherited(element, "RedirectAudioCapture"),
            InheritRdpSecurity = protocol == "RDP" && inheritSecurity,
            InheritRdpOptions = false,
            RdpOptions = rdp
        };
    }

    private static RdpConnectionOptions ReadRdpOptions(XElement element, RdpConnectionOptions? defaults)
    {
        var source = defaults ?? new RdpConnectionOptions();
        int colorDepth = RdpOptionChoices.ParseMRemoteColorDepth(Attribute(element, "Colors"), source.ColorDepth);
        var resolution = RdpOptionChoices.ParseMRemoteResolution(Attribute(element, "Resolution"));
        var audio = Attribute(element, "RedirectSound");
        var gateway = Attribute(element, "RDGatewayUsageMethod");
        var usage = gateway.Equals("Always", StringComparison.OrdinalIgnoreCase) ? RdpGatewayUsageMethod.Always :
            gateway.Equals("Detect", StringComparison.OrdinalIgnoreCase) ? RdpGatewayUsageMethod.Detect : RdpGatewayUsageMethod.Direct;
        var audioMode = audio.Contains("Remote", StringComparison.OrdinalIgnoreCase) ? RdpAudioRedirection.PlayOnRemote :
            audio.Contains("DoNotPlay", StringComparison.OrdinalIgnoreCase) ? RdpAudioRedirection.Disabled : RdpAudioRedirection.PlayOnClient;
        return source with
        {
            Domain = Inherited(element, "Domain") ? source.Domain : Attribute(element, "Domain"),
            DesktopWidth = Inherited(element, "Resolution") ? source.DesktopWidth : resolution.Width,
            DesktopHeight = Inherited(element, "Resolution") ? source.DesktopHeight : resolution.Height,
            SmartSizing = Inherited(element, "Resolution") ? source.SmartSizing : RdpOptionChoices.IsMRemoteSmartSizing(Attribute(element, "Resolution")),
            ColorDepth = Inherited(element, "Colors") ? source.ColorDepth : colorDepth,
            RedirectDrives = Inherited(element, "RedirectDiskDrives") ? source.RedirectDrives : ParseBool(Attribute(element, "RedirectDiskDrives"), source.RedirectDrives),
            RedirectPrinters = Inherited(element, "RedirectPrinters") ? source.RedirectPrinters : ParseBool(Attribute(element, "RedirectPrinters"), source.RedirectPrinters),
            RedirectClipboard = Inherited(element, "RedirectClipboard") ? source.RedirectClipboard : ParseBool(Attribute(element, "RedirectClipboard"), source.RedirectClipboard),
            RedirectMicrophone = Inherited(element, "RedirectAudioCapture") ? source.RedirectMicrophone : ParseBool(Attribute(element, "RedirectAudioCapture"), source.RedirectMicrophone),
            GatewayHost = Inherited(element, "RDGatewayHostname") ? source.GatewayHost : Attribute(element, "RDGatewayHostname"),
            GatewayUsage = Inherited(element, "RDGatewayUsageMethod") ? source.GatewayUsage : usage,
            // mRemoteNG's UseConnectionCredentials flag controls credential sharing, not
            // the gateway authentication method. Gateway auth type is not represented by
            // this confCons attribute, so retain the inherited/default auth selection.
            GatewayAuthentication = source.GatewayAuthentication,
            AudioRedirection = Inherited(element, "RedirectSound") ? source.AudioRedirection : audioMode,
            EnableNetworkLevelAuthentication = Inherited(element, "UseCredSsp") ? source.EnableNetworkLevelAuthentication : ParseBool(Attribute(element, "UseCredSsp"), source.EnableNetworkLevelAuthentication),
            ServerAuthenticationLevel = Inherited(element, "RDPAuthenticationLevel") ? source.ServerAuthenticationLevel : RdpOptionChoices.ParseMRemoteServerAuthentication(Attribute(element, "RDPAuthenticationLevel")),
            UseMultipleMonitors = Inherited(element, "UseMultipleMonitors") ? source.UseMultipleMonitors : ParseBool(Attribute(element, "UseMultipleMonitors"), source.UseMultipleMonitors),
            GatewayUsername = Inherited(element, "RDGatewayUsername") ? source.GatewayUsername : Attribute(element, "RDGatewayUsername"),
            GatewayDomain = Inherited(element, "RDGatewayDomain") ? source.GatewayDomain : Attribute(element, "RDGatewayDomain"),
            UseConnectionCredentials = Inherited(element, "RDGatewayUseConnectionCredentials")
                ? source.UseConnectionCredentials
                : ParseYesNo(Attribute(element, "RDGatewayUseConnectionCredentials"), source.UseConnectionCredentials)
        };
    }

    private static string NormalizeProtocol(string value) => value.Trim().ToUpperInvariant() switch
    {
        "RDP" => "RDP",
        "SSH" or "SSH2" => "SSH",
        "VNC" => "VNC",
        "HTTP" => "HTTP",
        "HTTPS" => "HTTPS",
        "TELNET" => "TELNET",
        "" => throw new InvalidDataException("An mRemoteNG connection has no protocol."),
        _ => throw new InvalidDataException($"The mRemoteNG protocol '{value}' is not supported for import.")
    };

    private static bool Inherited(XElement element, string property) => ParseBool(Attribute(element, "Inherit" + property));
    private static bool ParseBool(string value, bool fallback = false) => bool.TryParse(value, out var parsed) ? parsed : fallback;
    private static bool ParseYesNo(string value, bool fallback) => value.Trim().ToLowerInvariant() switch
    {
        "yes" => true,
        "no" => false,
        _ => ParseBool(value, fallback)
    };
    private static int? ParsePort(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
            return port;
        throw new InvalidDataException("An mRemoteNG item contains an invalid port. Use an empty value for inheritance or a port from 1 to 65535.");
    }
    private static string Attribute(XElement element, string name) => (string?)element.Attribute(name) ?? "";
}
