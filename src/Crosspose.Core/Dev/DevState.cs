using YamlDotNet.Serialization;

namespace Crosspose.Core.Dev;

/// <summary>Which services of one deployment are in dev mode and the host folders chosen for them (<c>dev/crosspose-dev.state.yml</c>).</summary>
public sealed class DevState
{
    public const string FileName = "crosspose-dev.state.yml";

    [YamlMember(Alias = "services")]
    public Dictionary<string, DevServiceState> Services { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DevServiceState Get(string service)
    {
        if (!Services.TryGetValue(service, out var state))
        {
            state = new DevServiceState();
            Services[service] = state;
        }
        return state;
    }

    public static string PathFor(string root) => Path.Combine(root, DevManifest.DirectoryName, FileName);

    public static DevState Load(string root)
    {
        var path = PathFor(root);
        if (!File.Exists(path)) return new DevState();
        var state = DevManifest.Deserializer.Deserialize<DevState>(File.ReadAllText(path)) ?? new DevState();
        state.Services = new Dictionary<string, DevServiceState>(state.Services, StringComparer.OrdinalIgnoreCase);
        return state;
    }

    public void Save(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, DevManifest.DirectoryName));
        File.WriteAllText(PathFor(root), DevManifest.Serializer.Serialize(this));
    }
}

public sealed class DevServiceState
{
    [YamlMember(Alias = "enabled")]
    public bool Enabled { get; set; }

    [YamlMember(Alias = "debug")]
    public bool Debug { get; set; }

    /// <summary>Host folder per variable, as Windows paths.</summary>
    [YamlMember(Alias = "paths")]
    public Dictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);
}
