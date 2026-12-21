using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Dev;

/// <summary>Dev override files and variables one compose invocation needs, per runtime.</summary>
public sealed class DevOverlaySet
{
    public static readonly DevOverlaySet Empty = new();

    public List<string> DockerFiles { get; } = new();
    public List<string> PodmanFiles { get; } = new();
    public Dictionary<string, string> DockerEnvironment { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> PodmanEnvironment { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string> FilesFor(ComposePlatform platform) => platform == ComposePlatform.Docker ? DockerFiles : PodmanFiles;
    public IReadOnlyDictionary<string, string> EnvironmentFor(ComposePlatform platform) => platform == ComposePlatform.Docker ? DockerEnvironment : PodmanEnvironment;
}

public static class DevOverlayResolver
{
    /// <summary>
    /// Override files for every service in dev mode whose workload is in <paramref name="workloads"/>, to append after the
    /// base compose files. A service whose folder is unset or missing is left out so a plain up still works.
    /// </summary>
    public static DevOverlaySet Resolve(string root, IEnumerable<string> workloads, ILogger logger)
    {
        var manifest = DevManifest.Load(root);
        if (manifest.Services.Count == 0) return DevOverlaySet.Empty;
        var state = DevState.Load(root);
        var inScope = new HashSet<string>(workloads, StringComparer.OrdinalIgnoreCase);
        var set = new DevOverlaySet();

        foreach (var entry in manifest.Services)
        {
            if (!state.Services.TryGetValue(entry.Service, out var svcState) || !svcState.Enabled) continue;
            if (!inScope.Contains(entry.Workload)) continue;

            var missing = entry.Variables
                .Where(v => !svcState.Paths.TryGetValue(v, out var p) || string.IsNullOrWhiteSpace(p) || !Directory.Exists(p))
                .ToList();
            if (missing.Count > 0)
            {
                logger.LogError("event=dev.overlay.skipped service={Service} reason=folder_missing variables={Variables}", entry.Service, string.Join(",", missing));
                continue;
            }

            var platform = entry.IsWindows ? ComposePlatform.Docker : ComposePlatform.Podman;
            var files = platform == ComposePlatform.Docker ? set.DockerFiles : set.PodmanFiles;
            var env = platform == ComposePlatform.Docker ? set.DockerEnvironment : set.PodmanEnvironment;

            files.Add(Path.Combine(root, entry.Override));
            if (svcState.Debug && !string.IsNullOrWhiteSpace(entry.DebugOverride))
            {
                files.Add(Path.Combine(root, entry.DebugOverride));
            }

            foreach (var variable in entry.Variables)
            {
                var hostPath = Path.GetFullPath(svcState.Paths[variable]);
                env[variable] = platform == ComposePlatform.Docker ? hostPath : QuoteForShell(WslRunner.ToWslPath(hostPath));
            }
        }

        return set;
    }

    // Podman env reaches WSL as `env KEY=value` on a shell command line.
    private static string QuoteForShell(string value) =>
        value.IndexOfAny(new[] { ' ', '\'', '"', '$', '&', ';', '(', ')' }) >= 0 ? "'" + value.Replace("'", "'\\''") + "'" : value;
}
