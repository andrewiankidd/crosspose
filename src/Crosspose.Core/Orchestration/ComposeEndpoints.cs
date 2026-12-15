using YamlDotNet.Serialization;

namespace Crosspose.Core.Orchestration;

internal sealed record ComposeEndpoint(string Service, int HostPort, int ContainerPort);

internal static class ComposeEndpoints
{
    public static IReadOnlyList<ComposeEndpoint> Describe(IEnumerable<string> composeYamls)
    {
        var result = new List<ComposeEndpoint>();
        var deserializer = new DeserializerBuilder().Build();

        foreach (var yaml in composeYamls)
        {
            var root = deserializer.Deserialize<Dictionary<object, object?>>(yaml);
            if (root is null || !root.TryGetValue("services", out var servicesObj) || servicesObj is not Dictionary<object, object?> services)
                continue;

            foreach (var (nameObj, defObj) in services)
            {
                if (nameObj?.ToString() is not { } name || defObj is not Dictionary<object, object?> def) continue;
                if (!def.TryGetValue("ports", out var portsObj) || portsObj is not List<object?> ports) continue;

                foreach (var port in ports)
                {
                    var parts = port?.ToString()?.Split('/')[0].Split(':');
                    if (parts is { Length: >= 2 } && int.TryParse(parts[^2], out var host) && int.TryParse(parts[^1], out var container))
                        result.Add(new ComposeEndpoint(name, host, container));
                }
            }
        }

        return result;
    }
}
