using System.Text.Json;
using YamlDotNet.Serialization;

namespace Crosspose.Core.Orchestration;

internal sealed record PodmanContainerInfo(string Name, string Service, string State, string Status, int ExitCode, string Project = "", bool IsJob = false);

internal sealed record ServiceDependency(string Service, string Condition);

// podman-compose 1.x does not honour depends_on conditions, so the driver starts Created containers itself and uses this to decide when.
internal static class PodmanStartGate
{
    public static IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>> ParseDependencies(IEnumerable<string> composeYamls)
    {
        var result = new Dictionary<string, IReadOnlyList<ServiceDependency>>(StringComparer.OrdinalIgnoreCase);
        var deserializer = new DeserializerBuilder().Build();

        foreach (var yaml in composeYamls)
        {
            var root = deserializer.Deserialize<Dictionary<object, object?>>(yaml);
            if (root is null || !root.TryGetValue("services", out var servicesObj) || servicesObj is not Dictionary<object, object?> services)
                continue;

            foreach (var (nameObj, defObj) in services)
            {
                if (nameObj?.ToString() is not { } name || defObj is not Dictionary<object, object?> def) continue;
                if (!def.TryGetValue("depends_on", out var dependsOn) || dependsOn is null) continue;

                var deps = new List<ServiceDependency>();
                if (dependsOn is Dictionary<object, object?> map)
                {
                    foreach (var (depName, depDef) in map)
                    {
                        var condition = depDef is Dictionary<object, object?> d && d.TryGetValue("condition", out var c) ? c?.ToString() : null;
                        deps.Add(new ServiceDependency(depName.ToString()!, condition ?? "service_started"));
                    }
                }
                else if (dependsOn is List<object?> list)
                {
                    deps.AddRange(list.Select(x => new ServiceDependency(x?.ToString() ?? "", "service_started")).Where(d => d.Service.Length > 0));
                }

                result[name] = deps;
            }
        }

        return result;
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ParseRestartAfter(IEnumerable<string> composeYamls)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var deserializer = new DeserializerBuilder().Build();
        foreach (var yaml in composeYamls)
        {
            var root = deserializer.Deserialize<Dictionary<object, object?>>(yaml);
            if (root is null || !root.TryGetValue("services", out var servicesObj) || servicesObj is not Dictionary<object, object?> services)
                continue;
            foreach (var (nameObj, defObj) in services)
            {
                if (nameObj?.ToString() is not { } name || defObj is not Dictionary<object, object?> def) continue;
                if (def.TryGetValue("x-crosspose-restart-after", out var after) && after is List<object?> list)
                    result[name] = list.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            }
        }
        return result;
    }

    // A trigger counts once it has been seen unfinished in this up and then finishes, so a job left over from an earlier up does not fire it.
    public static IReadOnlyList<string> DueRestarts(
        IReadOnlyDictionary<string, IReadOnlyList<string>> restartAfter,
        IReadOnlyCollection<PodmanContainerInfo> containers,
        ISet<string> triggersSeenUnfinished,
        ISet<string> restarted)
    {
        foreach (var c in containers.Where(c => c.State is not ("exited" or "stopped")))
            triggersSeenUnfinished.Add(c.Service);
        var due = new List<string>();
        foreach (var (service, triggers) in restartAfter)
        {
            if (restarted.Contains(service)) continue;
            var fired = triggers.Any(t => triggersSeenUnfinished.Contains(t)
                && containers.Any(c => c.Service.Equals(t, StringComparison.OrdinalIgnoreCase) && c.State is "exited" or "stopped"));
            if (fired && containers.Any(c => c.Service.Equals(service, StringComparison.OrdinalIgnoreCase) && c.State == "running"))
                due.Add(service);
        }
        return due;
    }

    public static bool AwaitingRestartTrigger(
        IReadOnlyDictionary<string, IReadOnlyList<string>> restartAfter,
        IReadOnlyCollection<PodmanContainerInfo> containers,
        ISet<string> restarted) =>
        restartAfter.Any(kv => !restarted.Contains(kv.Key) && kv.Value.Any(t =>
            containers.Any(c => c.Service.Equals(t, StringComparison.OrdinalIgnoreCase) && c.State is not ("exited" or "stopped"))));

    /// <summary>docker-compose --force-recreate creates the replacement as "&lt;12 hex&gt;_&lt;name&gt;" and starts it itself once the old one is gone.</summary>
    public static bool IsRecreateTemporary(string name) =>
        name.Length > 13 && name[12] == '_' && name.Take(12).All(Uri.IsHexDigit);

    public static IReadOnlyList<PodmanContainerInfo> ParseContainers(string psJson)
    {
        var list = new List<PodmanContainerInfo>();
        if (string.IsNullOrWhiteSpace(psJson)) return list;

        using var doc = JsonDocument.Parse(psJson);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var name = item.TryGetProperty("Names", out var names) && names.GetArrayLength() > 0 ? names[0].GetString() ?? "" : "";
            var labels = item.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object ? l : default;
            var service = Label(labels, "io.podman.compose.service", "com.docker.compose.service");
            var state = item.TryGetProperty("State", out var st) ? st.GetString() ?? "" : "";
            var status = item.TryGetProperty("Status", out var ss) ? ss.GetString() ?? "" : "";
            var exit = item.TryGetProperty("ExitCode", out var ec) && ec.TryGetInt32(out var code) ? code : 0;
            var project = Label(labels, "io.podman.compose.project", "com.docker.compose.project");
            var isJob = Label(labels, "crosspose.job").Equals("true", StringComparison.OrdinalIgnoreCase);
            list.Add(new PodmanContainerInfo(name, service, state, status, exit, project, isJob));
        }

        return list;
    }

    // podman-compose labels io.podman.compose.*; Docker Compose as podman's provider labels com.docker.compose.*.
    private static string Label(JsonElement labels, params string[] keys)
    {
        if (labels.ValueKind != JsonValueKind.Object) return "";
        foreach (var key in keys)
            if (labels.TryGetProperty(key, out var v) && v.GetString() is { Length: > 0 } value) return value;
        return "";
    }

    public static bool CanStart(
        string service,
        IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>> dependencies,
        IReadOnlyCollection<PodmanContainerInfo> containers)
    {
        if (!dependencies.TryGetValue(service, out var deps)) return true;

        foreach (var dep in deps)
        {
            var targets = containers.Where(c => c.Service.Equals(dep.Service, StringComparison.OrdinalIgnoreCase)).ToList();
            if (targets.Count == 0) continue;
            if (!targets.All(t => IsSatisfied(dep.Condition, t))) return false;
        }

        return true;
    }

    // podman-compose up leaves a project's stopped containers stopped, where docker compose up starts them again.
    // A one-shot job that already exited 0 stays finished: starting it again would re-run its work.
    public static IReadOnlySet<string> StoppedInProject(
        IEnumerable<PodmanContainerInfo> containers,
        string project,
        IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>>? dependencies = null)
    {
        var oneShot = OneShotServices(dependencies);
        return containers.Where(c => c.State is "exited" or "stopped" && c.Project.Equals(project, StringComparison.OrdinalIgnoreCase))
                         .Where(c => !(c.ExitCode == 0 && (c.IsJob || oneShot.Contains(c.Service))))
                         .Select(c => c.Name)
                         .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlySet<string> OneShotServices(IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>>? dependencies) =>
        (dependencies ?? new Dictionary<string, IReadOnlyList<ServiceDependency>>())
            .SelectMany(kv => kv.Value)
            .Where(d => d.Condition == "service_completed_successfully")
            .Select(d => d.Service)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // Podman refuses to replace a container another container depends on, so recreating a service takes its dependents with it.
    public static IReadOnlyList<string> WithDependents(
        IReadOnlyList<string> services,
        IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>> dependencies)
    {
        var result = new List<string>(services);
        var seen = new HashSet<string>(services, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Count; i++)
        {
            foreach (var (dependent, deps) in dependencies)
            {
                if (deps.Any(d => d.Service.Equals(result[i], StringComparison.OrdinalIgnoreCase)) && seen.Add(dependent))
                    result.Add(dependent);
            }
        }
        return result;
    }

    private static bool IsSatisfied(string condition, PodmanContainerInfo c) => condition switch
    {
        "service_healthy" => c.State == "running" && c.Status.Contains("(healthy)", StringComparison.OrdinalIgnoreCase),
        "service_completed_successfully" => c.State is "exited" or "stopped" && c.ExitCode == 0,
        _ => c.State != "created" && c.State != "configured"
    };
}
