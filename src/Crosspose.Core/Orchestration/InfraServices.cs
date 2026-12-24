using YamlDotNet.Serialization;

namespace Crosspose.Core.Orchestration;

// Infra services (databases, emulators) carry the crosspose.infra label; up leaves a running one alone so its data survives.
internal static class InfraServices
{
    public const string Label = "crosspose.infra";

    public static (IReadOnlyList<string> All, IReadOnlySet<string> Infra) Parse(IEnumerable<string> composeYamls)
    {
        var all = new List<string>();
        var infra = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deserializer = new DeserializerBuilder().Build();
        foreach (var yaml in composeYamls)
        {
            var root = deserializer.Deserialize<Dictionary<object, object?>>(yaml);
            if (root?.GetValueOrDefault("services") is not Dictionary<object, object?> services) continue;
            foreach (var (nameObj, defObj) in services)
            {
                if (nameObj?.ToString() is not { } name) continue;
                if (!all.Contains(name, StringComparer.OrdinalIgnoreCase)) all.Add(name);
                if (defObj is Dictionary<object, object?> def && HasLabel(def.GetValueOrDefault("labels"))) infra.Add(name);
            }
        }
        return (all, infra);
    }

    // The services to name on up: everything except infra that is already running; null when nothing is skipped.
    public static IReadOnlyList<string>? ServicesToUp(IReadOnlyList<string> all, IReadOnlySet<string> infra, IEnumerable<string> running)
    {
        var keep = running.Where(infra.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return keep.Count == 0 ? null : all.Where(s => !keep.Contains(s)).ToList();
    }

    private static bool HasLabel(object? labels) => labels switch
    {
        Dictionary<object, object?> map => map.TryGetValue(Label, out var v) && string.Equals(v?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        List<object?> list => list.Any(l => string.Equals(l?.ToString(), $"{Label}=true", StringComparison.OrdinalIgnoreCase)),
        _ => false
    };
}
