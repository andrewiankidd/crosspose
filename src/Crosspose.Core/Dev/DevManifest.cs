using Crosspose.Core.Configuration;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Crosspose.Core.Dev;

/// <summary>
/// What dekompose generated for dev mode: one entry per service with a dev profile, naming its override files
/// and the variables a user fills in. Lives at <c>dev/crosspose-dev.yml</c> in the compose output.
/// </summary>
public sealed class DevManifest
{
    public const string DirectoryName = "dev";
    public const string FileName = "crosspose-dev.yml";

    [YamlMember(Alias = "services")]
    public List<DevServiceEntry> Services { get; set; } = new();

    public DevServiceEntry? Find(string service) =>
        Services.FirstOrDefault(s => s.Service.Equals(service, StringComparison.OrdinalIgnoreCase));

    public static string PathFor(string root) => Path.Combine(root, DirectoryName, FileName);

    public static DevManifest Load(string root)
    {
        var path = PathFor(root);
        if (!File.Exists(path)) return new DevManifest();
        return Deserializer.Deserialize<DevManifest>(File.ReadAllText(path)) ?? new DevManifest();
    }

    public void Save(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, DirectoryName));
        File.WriteAllText(PathFor(root), Serializer.Serialize(this));
    }

    /// <summary>Compose service a container belongs to: strips the <c>&lt;project&gt;-</c>/<c>&lt;project&gt;_</c> prefix and the replica suffix.</summary>
    public DevServiceEntry? MatchContainer(string containerName, string? project)
    {
        var name = containerName.TrimStart('/');
        if (!string.IsNullOrWhiteSpace(project) && name.StartsWith(project, StringComparison.OrdinalIgnoreCase) && name.Length > project.Length + 1)
        {
            name = name[(project.Length + 1)..];
        }
        var direct = Find(name);
        if (direct is not null) return direct;
        var cut = name.LastIndexOfAny(new[] { '-', '_' });
        return cut > 0 && int.TryParse(name[(cut + 1)..], out _) ? Find(name[..cut]) : null;
    }

    internal static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(NullNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    internal static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(NullNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitEmptyCollections)
        .Build();
}

public sealed class DevServiceEntry
{
    [YamlMember(Alias = "service")]
    public string Service { get; set; } = string.Empty;

    [YamlMember(Alias = "workload")]
    public string Workload { get; set; } = string.Empty;

    [YamlMember(Alias = "os")]
    public string Os { get; set; } = "linux";

    /// <summary>Override file relative to the compose root, applied while the service is in dev mode.</summary>
    [YamlMember(Alias = "override")]
    public string Override { get; set; } = string.Empty;

    /// <summary>Override file applied on top while debugging is on, if the profile has a debug section.</summary>
    [YamlMember(Alias = "debug-override")]
    public string? DebugOverride { get; set; }

    [YamlMember(Alias = "mounts")]
    public List<DevMountEntry> Mounts { get; set; } = new();

    [YamlMember(Alias = "build")]
    public DevBuildEntry? Build { get; set; }

    [YamlMember(Alias = "watch")]
    public DekomposeDevWatch? Watch { get; set; }

    [YamlMember(Alias = "commands")]
    public List<DekomposeDevCommand> Commands { get; set; } = new();

    [YamlIgnore]
    public bool IsWindows => Os.Equals("windows", StringComparison.OrdinalIgnoreCase);

    [YamlIgnore]
    public IEnumerable<string> Variables =>
        Mounts.Select(m => m.Variable).Concat(Build is null ? Enumerable.Empty<string>() : new[] { Build.Variable });

    /// <summary>restart, recreate, rebuild or none.</summary>
    [YamlIgnore]
    public string EffectiveAction =>
        string.IsNullOrWhiteSpace(Watch?.Action) ? (Build is not null ? "rebuild" : "restart") : Watch!.Action!.Trim().ToLowerInvariant();

    [YamlIgnore]
    public int EffectiveDebounceMs => Watch?.DebounceMs is > 0 ? Watch.DebounceMs.Value : 1500;
}

public sealed class DevMountEntry
{
    [YamlMember(Alias = "target")]
    public string Target { get; set; } = string.Empty;

    [YamlMember(Alias = "hint")]
    public string? Hint { get; set; }

    [YamlMember(Alias = "variable")]
    public string Variable { get; set; } = string.Empty;

    [YamlMember(Alias = "read-only")]
    public bool ReadOnly { get; set; }
}

public sealed class DevBuildEntry
{
    [YamlMember(Alias = "hint")]
    public string? Hint { get; set; }

    [YamlMember(Alias = "variable")]
    public string Variable { get; set; } = string.Empty;

    [YamlMember(Alias = "dockerfile")]
    public string? Dockerfile { get; set; }
}

public static class DevHints
{
    public const string WorkspaceToken = "{workspace}";

    public static string? Expand(string? hint, string? workspaceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(hint)) return hint;
        var root = workspaceRoot ?? CrossposeEnvironment.DevWorkspaceRoot;
        var expanded = hint.Replace(WorkspaceToken, root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        return Environment.ExpandEnvironmentVariables(expanded);
    }

    /// <summary>Variable name for a service's dev path, e.g. CROSSPOSE_DEV_WEB_API_0 or CROSSPOSE_DEV_WEB_API_BUILD.</summary>
    public static string Variable(string service, string suffix)
    {
        var chars = service.Select(c => char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_').ToArray();
        return $"CROSSPOSE_DEV_{new string(chars)}_{suffix}";
    }
}
