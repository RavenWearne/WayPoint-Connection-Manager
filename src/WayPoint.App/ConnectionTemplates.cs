using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WayPoint.App;

public enum TemplateFieldMode { Fixed, Inherit, PromptRequired, PromptOptional }

public sealed record ConnectionTemplate
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Protocol { get; init; } = "RDP";
    public string Host { get; init; } = "";
    public string Username { get; init; } = "";
    public int? Port { get; init; }
    public RdpConnectionOptions RdpOptions { get; init; } = new();
    public SshConnectionOptions SshOptions { get; init; } = new();
    public string HostKeyFingerprint { get; init; } = "";
    public bool IsDefault { get; init; }
    public TemplateFieldMode HostMode { get; init; } = TemplateFieldMode.PromptRequired;
    public TemplateFieldMode UsernameMode { get; init; } = TemplateFieldMode.PromptOptional;
    public TemplateFieldMode PortMode { get; init; } = TemplateFieldMode.Inherit;
    public TemplateFieldMode RdpOptionsMode { get; init; } = TemplateFieldMode.Fixed;
    public TemplateFieldMode SshOptionsMode { get; init; } = TemplateFieldMode.Fixed;
    public TemplateFieldMode? RdpDomainMode { get; init; }
    public TemplateFieldMode? RdpDisplayMode { get; init; }
    public TemplateFieldMode? RdpColorDepthMode { get; init; }
    public TemplateFieldMode? RdpRedirectionMode { get; init; }
    public TemplateFieldMode? RdpGatewayMode { get; init; }
    public TemplateFieldMode? RdpAudioMode { get; init; }
    public TemplateFieldMode? RdpSecurityMode { get; init; }
    [JsonIgnore] public TemplateFieldMode EffectiveRdpDomainMode => RdpDomainMode ?? RdpOptionsMode;
    [JsonIgnore] public TemplateFieldMode EffectiveRdpDisplayMode => RdpDisplayMode ?? RdpOptionsMode;
    [JsonIgnore] public TemplateFieldMode EffectiveRdpColorDepthMode => RdpColorDepthMode ?? RdpOptionsMode;
    [JsonIgnore] public TemplateFieldMode EffectiveRdpRedirectionMode => RdpRedirectionMode ?? RdpOptionsMode;
    [JsonIgnore] public TemplateFieldMode EffectiveRdpGatewayMode => RdpGatewayMode ?? RdpOptionsMode;
    [JsonIgnore] public TemplateFieldMode EffectiveRdpAudioMode => RdpAudioMode ?? RdpOptionsMode;
    [JsonIgnore] public TemplateFieldMode EffectiveRdpSecurityMode => RdpSecurityMode ?? RdpOptionsMode;
    [JsonIgnore] public bool PromptsForRdpSettings => new[] { EffectiveRdpDomainMode, EffectiveRdpDisplayMode, EffectiveRdpColorDepthMode, EffectiveRdpRedirectionMode, EffectiveRdpGatewayMode, EffectiveRdpAudioMode, EffectiveRdpSecurityMode }.Any(mode => mode is TemplateFieldMode.PromptRequired or TemplateFieldMode.PromptOptional);
    public override string ToString() => Name;
}

public interface IConnectionTemplateRepository
{
    IReadOnlyList<ConnectionTemplate> Load();
    void Save(IReadOnlyList<ConnectionTemplate> templates);
}

/// <summary>Local template metadata only. Credentials are never part of the template model.</summary>
public sealed class LocalTemplateRepository(string path, bool protect = true, bool migrateLegacy = true) : IConnectionTemplateRepository
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    public IReadOnlyList<ConnectionTemplate> Load()
    {
        using var workspaceLock = AcquireStoreLock();
        if (!File.Exists(path)) return Array.Empty<ConnectionTemplate>();
        var stored = JsonSerializer.Deserialize<List<ConnectionTemplate>>(protect || ProtectedStoreFile.IsProtected(path) ? ProtectedStoreFile.Read(path) : File.ReadAllText(path), Options) ?? throw new InvalidDataException("Template file is empty or invalid.");
        if (stored.Any(template => template is null)) throw new InvalidDataException("Template file contains an empty entry.");
        var templates = stored.Select(NormalizeTemplate).ToList();
        ValidateAll(templates);
        if (protect && migrateLegacy && !ProtectedStoreFile.IsProtected(path)) ProtectedStoreFile.Migrate(path);
        return templates;
    }
    public void Save(IReadOnlyList<ConnectionTemplate> templates)
    {
        using var workspaceLock = AcquireStoreLock();
        ValidateAll(templates);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(templates, Options);
        if (protect) ProtectedStoreFile.Write(temp, json); else File.WriteAllText(temp, json);
        if (File.Exists(path)) File.Copy(path, path + ".bak", true);
        AtomicFile.Replace(temp, path);
    }
    private IDisposable AcquireStoreLock()
    {
        string fullPath = Path.GetFullPath(path);
        string workspaceConnectionPath = Path.Combine(Path.GetDirectoryName(fullPath)!, "connections.json");
        return LocalConnectionRepository.AcquireWorkspaceLock(workspaceConnectionPath);
    }
    public static void ValidateAll(IReadOnlyList<ConnectionTemplate> templates)
    {
        if (templates.Count > 10000 || templates.Any(t => t is null) || templates.Select(t => t.Id).Distinct().Count() != templates.Count ||
            templates.Select(t => t.Name?.Trim() ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() != templates.Count || templates.Count(t => t.IsDefault) > 1)
            throw new InvalidDataException("Template list contains duplicates or exceeds the limit.");
        foreach (var t in templates)
        {
            if (t.Id == Guid.Empty || string.IsNullOrWhiteSpace(t.Name) || t.Name != t.Name.Trim() || t.Name.Length > 256 || t.Description is null || t.Description.Length > 10000 ||
                t.Protocol is null || t.Host is null || t.Host.Length > 2048 || t.Username is null || t.Username.Length > 256 || t.HostKeyFingerprint is null || t.HostKeyFingerprint.Length > 128 ||
                (t.HostKeyFingerprint.Length > 0 && (!t.Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) || !SshHostKeyFingerprint.IsValid(t.HostKeyFingerprint))) ||
                t.Port is < 1 or > 65535 || t.RdpOptions is null || !t.RdpOptions.IsValid(t.EffectiveRdpGatewayMode == TemplateFieldMode.Fixed) || t.SshOptions is null || !t.SshOptions.IsValid() || !Enum.IsDefined(t.HostMode) || !Enum.IsDefined(t.UsernameMode) || !Enum.IsDefined(t.PortMode) || !Enum.IsDefined(t.RdpOptionsMode) || !Enum.IsDefined(t.SshOptionsMode) ||
                !new[] { "RDP", "SSH", "HTTP", "HTTPS", "VNC", "TELNET" }.Contains(t.Protocol, StringComparer.OrdinalIgnoreCase) ||
                t.HostMode is TemplateFieldMode.Inherit or TemplateFieldMode.PromptOptional || (t.HostMode == TemplateFieldMode.Fixed && string.IsNullOrWhiteSpace(t.Host)) ||
                (!t.Protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase) && (t.RdpOptionsMode != TemplateFieldMode.Fixed || t.RdpDomainMode.HasValue || t.RdpDisplayMode.HasValue || t.RdpColorDepthMode.HasValue || t.RdpRedirectionMode.HasValue || t.RdpGatewayMode.HasValue || t.RdpAudioMode.HasValue || t.RdpSecurityMode.HasValue)) ||
                (!t.Protocol.Equals("SSH", StringComparison.OrdinalIgnoreCase) && t.SshOptionsMode != TemplateFieldMode.Fixed) ||
                new[] { t.RdpDomainMode, t.RdpDisplayMode, t.RdpColorDepthMode, t.RdpRedirectionMode, t.RdpGatewayMode, t.RdpAudioMode, t.RdpSecurityMode }.Any(mode => mode.HasValue && (!Enum.IsDefined(mode.Value) || !t.Protocol.Equals("RDP", StringComparison.OrdinalIgnoreCase))) ||
                (t.PortMode == TemplateFieldMode.Fixed && !t.Port.HasValue))
                throw new InvalidDataException("A template contains invalid settings.");
        }
    }

    /// <summary>Imports independent copies and gives name collisions stable, human-readable suffixes.</summary>
    public static IReadOnlyList<ConnectionTemplate> MergeImported(IReadOnlyList<ConnectionTemplate> current, IReadOnlyList<ConnectionTemplate> incoming)
    {
        ValidateAll(current);
        if (current.Count + incoming.Count > 10000) throw new InvalidDataException("The template limit would be exceeded.");
        if (incoming.Any(template => template is null)) throw new InvalidDataException("Imported template list contains an empty entry.");
        var normalizedIncoming = incoming.Select(NormalizeTemplate).ToList();
        foreach (var item in normalizedIncoming) ValidateAll([item]);

        var names = current.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = current.ToList();
        foreach (var source in normalizedIncoming)
        {
            string baseName = source.Name.Trim();
            string candidate = baseName;
            int suffix = 2;
            while (!names.Add(candidate))
            {
                var marker = $" ({suffix++})";
                candidate = baseName[..Math.Min(baseName.Length, 256 - marker.Length)] + marker;
            }
            result.Add(source with { Id = Guid.NewGuid(), Name = candidate, IsDefault = !current.Any(t => t.IsDefault) && !result.Any(t => t.IsDefault) && source.IsDefault });
        }
        ValidateAll(result);
        return result;
    }

    private static ConnectionTemplate NormalizeTemplate(ConnectionTemplate template) =>
        template.HostMode == TemplateFieldMode.PromptOptional ? template with { HostMode = TemplateFieldMode.PromptRequired } : template;
}
