using System.Linq;
using YamlDotNet.Serialization;

namespace Crosspose.Core.Configuration;

public sealed class DekomposeConfiguration
{
    [YamlMember(Alias = "custom-rules")]
    public List<DekomposeRuleSet> CustomRules { get; set; } = new();
}

public sealed class DekomposeRuleSet
{
    [YamlMember(Alias = "match")]
    public string Match { get; set; } = "*";

    [YamlMember(Alias = "infra")]
    public List<DekomposeInfraDefinition> Infrastructure { get; set; } = new();

    [YamlMember(Alias = "secret-key-refs")]
    public Dictionary<string, List<DekomposeSecretDefinition>> SecretKeyRefs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Workload name prefixes that should always be treated as Windows, regardless of what
    /// nodeSelector the Helm chart emits. Use this when the chart doesn't set
    /// kubernetes.io/os: windows but the workload is Windows-based.
    /// </summary>
    [YamlMember(Alias = "windows-workloads")]
    public List<string> WindowsWorkloads { get; set; } = new();

    /// <summary>
    /// Env var names whose localhost / 127.0.0.1 / host.docker.internal value is a literal, not a host to reach,
    /// so it must not be rewritten to the NAT gateway on Windows (for example a Split.io localhost-mode key).
    /// </summary>
    [YamlMember(Alias = "keep-loopback-env")]
    public List<string> KeepLoopbackEnv { get; set; } = new();

    /// <summary>
    /// Glob patterns matching service hostnames that should be rewritten when --remap-ports
    /// is active. Supports a single <c>*</c> wildcard in the subdomain portion.
    /// Example: <c>local-*.example.com</c> matches <c>local-dev-svc-core.example.com</c>.
    /// Services present in the rendered chart are remapped to <c>http://localhost:&lt;port&gt;</c>;
    /// services absent (disabled in values) are blanked.
    /// </summary>
    [YamlMember(Alias = "local-service-match")]
    public List<string> LocalServiceMatch { get; set; } = new();

    /// <summary>
    /// Explicit URL replacements applied after automatic port remapping.
    /// Use this for external upstream URLs (services not deployed by this chart) that should
    /// be rewritten to a specific local address or cleared.
    /// </summary>
    [YamlMember(Alias = "url-overrides")]
    public List<DekomposeUrlOverride> UrlOverrides { get; set; } = new();

    /// <summary>
    /// Extra DNS names on the compose network, keyed by compose service name. Other services reach
    /// the service under each alias as well as under its own name.
    /// </summary>
    [YamlMember(Alias = "network-aliases")]
    public Dictionary<string, List<string>> NetworkAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One name per compose service that both other containers and a browser on the host reach it by, for URLs a browser
    /// follows (sign-in redirects, script and iframe roots). The name becomes a network alias, the service's container ports
    /// are published on the same host port numbers, and URLs to the service from services of the same OS use the name
    /// instead of the compose service name. Use a <c>*.localhost</c> name: browsers resolve it to loopback without a hosts entry.
    /// </summary>
    [YamlMember(Alias = "host-names")]
    public Dictionary<string, string> HostNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Infra defined for both OSes that a mixed render must run only once, keyed by infra name, valued linux or windows.
    /// Services on the other OS reach the kept instance across the OS boundary, so both sides share one store or broker.
    /// Single-OS renders are unaffected.
    /// </summary>
    [YamlMember(Alias = "shared-infra")]
    public Dictionary<string, string> SharedInfra { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Variants the chart offers when a single OS is targeted with --target-os, keyed by linux or windows.
    /// Each variant is a Helm values overlay applied after the profiles and the caller's own values, so what a variant sets wins.
    /// </summary>
    [YamlMember(Alias = "target-os")]
    public Dictionary<string, DekomposeTargetOs> TargetOs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Developer inner-loop profiles keyed by compose service name. Dekompose turns each into opt-in compose
    /// override files under <c>dev/</c>; nothing changes for a normal <c>up</c> until a mount is enabled.
    /// </summary>
    [YamlMember(Alias = "dev")]
    public Dictionary<string, DekomposeDevService> Dev { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extra start order, keyed by compose service name: the service waits for each listed service of the same OS, completed for
    /// a job, healthy for a service with a healthcheck, otherwise started. Listed services absent from the render are skipped.
    /// For startup reads that Kubernetes covers with retries or sync waves (an app opening a database a schema job creates).
    /// </summary>
    [YamlMember(Alias = "depends-on")]
    public Dictionary<string, List<string>> DependsOn { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Settings used only when dekompose targets Kubernetes (<c>--runtime kubernetes</c>); compose output ignores them.</summary>
    [YamlMember(Alias = "kubernetes")]
    public DekomposeKubernetes? Kubernetes { get; set; }

    /// <summary>
    /// Services to restart once, keyed by compose service name, after any of the listed services finishes during an up.
    /// For a service that reads state at startup that a later job writes, such as routes a registration job adds.
    /// Written to the compose file as <c>x-crosspose-restart-after</c>.
    /// </summary>
    [YamlMember(Alias = "restart-after")]
    public Dictionary<string, List<string>> RestartAfter { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DekomposeDevService
{
    [YamlMember(Alias = "linux")]
    public DekomposeDevProfile? Linux { get; set; }

    [YamlMember(Alias = "windows")]
    public DekomposeDevProfile? Windows { get; set; }

    public DekomposeDevProfile? ForOs(string os) =>
        os.Equals("windows", StringComparison.OrdinalIgnoreCase) ? Windows : Linux;
}

public sealed class DekomposeDevProfile
{
    /// <summary>Container paths a local folder can be bind-mounted over.</summary>
    [YamlMember(Alias = "mounts")]
    public List<DekomposeDevMount> Mounts { get; set; } = new();

    /// <summary>Build the image from a local folder instead of pulling it (for images whose build steps a mount would skip).</summary>
    [YamlMember(Alias = "build")]
    public DekomposeDevBuild? Build { get; set; }

    [YamlMember(Alias = "watch")]
    public DekomposeDevWatch? Watch { get; set; }

    /// <summary>Replaces the image entrypoint in dev mode, e.g. to copy a mounted build into place and then run the image's own entrypoint.</summary>
    [YamlMember(Alias = "entrypoint")]
    public List<string> Entrypoint { get; set; } = new();

    [YamlMember(Alias = "command")]
    public List<string> Command { get; set; } = new();

    [YamlMember(Alias = "environment")]
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Runs the container as this user in dev mode, e.g. root so a staging copy can write to an image folder a non-root user does not own.</summary>
    [YamlMember(Alias = "user")]
    public string? User { get; set; }

    /// <summary>Overrides applied only while debugging is switched on.</summary>
    [YamlMember(Alias = "debug")]
    public DekomposeDevDebug? Debug { get; set; }

    /// <summary>Steps run on every change before the watch action.</summary>
    [YamlMember(Alias = "commands")]
    public List<DekomposeDevCommand> Commands { get; set; } = new();
}

public sealed class DekomposeDevMount
{
    [YamlMember(Alias = "target")]
    public string Target { get; set; } = string.Empty;

    /// <summary>Suggested host folder. <c>{workspace}</c> expands to the configured workspace root.</summary>
    [YamlMember(Alias = "hint")]
    public string? Hint { get; set; }

    [YamlMember(Alias = "read-only")]
    public bool ReadOnly { get; set; }
}

public sealed class DekomposeDevBuild
{
    /// <summary>Suggested build context folder. <c>{workspace}</c> expands to the configured workspace root.</summary>
    [YamlMember(Alias = "hint")]
    public string? Hint { get; set; }

    /// <summary>Dockerfile path relative to the context.</summary>
    [YamlMember(Alias = "dockerfile")]
    public string? Dockerfile { get; set; }

    [YamlMember(Alias = "target")]
    public string? Target { get; set; }

    [YamlMember(Alias = "args")]
    public Dictionary<string, string> Args { get; set; } = new(StringComparer.Ordinal);
}

public sealed class DekomposeDevWatch
{
    /// <summary>restart, recreate, rebuild or none. Defaults to rebuild with a build, restart otherwise.</summary>
    [YamlMember(Alias = "action")]
    public string? Action { get; set; }

    [YamlMember(Alias = "debounce-ms")]
    public int? DebounceMs { get; set; }

    /// <summary>Glob patterns (file name or relative path); empty means every file.</summary>
    [YamlMember(Alias = "include")]
    public List<string> Include { get; set; } = new();

    [YamlMember(Alias = "ignore")]
    public List<string> Ignore { get; set; } = new();
}

public sealed class DekomposeDevDebug
{
    [YamlMember(Alias = "ports")]
    public List<string> Ports { get; set; } = new();

    [YamlMember(Alias = "entrypoint")]
    public List<string> Entrypoint { get; set; } = new();

    [YamlMember(Alias = "command")]
    public List<string> Command { get; set; } = new();

    [YamlMember(Alias = "environment")]
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.Ordinal);
}

public sealed class DekomposeDevCommand
{
    [YamlMember(Alias = "name")]
    public string? Name { get; set; }

    [YamlMember(Alias = "run")]
    public string Run { get; set; } = string.Empty;

    /// <summary>host (Windows, in the first mounted folder) or container (compose exec in the service).</summary>
    [YamlMember(Alias = "in")]
    public string In { get; set; } = "container";
}

public sealed class DekomposeKubernetes
{
    /// <summary>Controllers the chart's custom kinds need to run, applied from their published manifests before the chart is installed.</summary>
    [YamlMember(Alias = "controllers")]
    public List<DekomposeKubernetesController> Controllers { get; set; } = new();

    /// <summary>Helm values applied after all others when the chart is installed on the local cluster (for example one replica per workload).</summary>
    [YamlMember(Alias = "values")]
    public Dictionary<string, object?> Values { get; set; } = new();

    /// <summary>Resources for infra services on the local cluster, by infra name; compose output is unchanged.</summary>
    [YamlMember(Alias = "infra")]
    public Dictionary<string, DekomposeKubernetesInfra> Infra { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DekomposeKubernetesInfra
{
    /// <summary>Memory limit and request, as Kubernetes quantities (3Gi). Without one, a pod such as SQL Server sizes itself to the whole node.</summary>
    [YamlMember(Alias = "memory")]
    public string? Memory { get; set; }

    /// <summary>CPU limit (2, 500m); the request is left to the cluster.</summary>
    [YamlMember(Alias = "cpu")]
    public string? Cpu { get; set; }
}

public sealed class DekomposeKubernetesController
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    [YamlMember(Alias = "namespace")]
    public string Namespace { get; set; } = string.Empty;

    /// <summary>URL of the controller's install manifest, applied with kubectl.</summary>
    [YamlMember(Alias = "manifest")]
    public string Manifest { get; set; } = string.Empty;
}

public sealed class DekomposeTargetOs
{
    [YamlMember(Alias = "values")]
    public Dictionary<string, object?> Values { get; set; } = new();

    /// <summary><c>host-names</c> used only when this OS is targeted, for names whose ports suit one OS (Windows holds port 80).</summary>
    [YamlMember(Alias = "host-names")]
    public Dictionary<string, string> HostNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DekomposeUrlOverride
{
    /// <summary>The URL fragment to find (exact substring match, case-insensitive).</summary>
    [YamlMember(Alias = "from")]
    public string From { get; set; } = string.Empty;

    /// <summary>The replacement value. Use an empty string to blank the URL.</summary>
    [YamlMember(Alias = "to")]
    public string To { get; set; } = string.Empty;

    /// <summary>Env var names the override is limited to; empty applies it to every remapped value.</summary>
    [YamlMember(Alias = "env")]
    public List<string> Env { get; set; } = new();
}

public sealed class DekomposeInfraDefinition
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    [YamlMember(Alias = "image")]
    public string Image { get; set; } = string.Empty;

    [YamlMember(Alias = "command")]
    public string? Command { get; set; }

    [YamlMember(Alias = "environment")]
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [YamlMember(Alias = "ports")]
    public List<object> PortsRaw { get; set; } = new();

    [YamlMember(Alias = "healthcheck")]
    public Dictionary<string, object?>? Healthcheck { get; set; }

    [YamlMember(Alias = "volumes")]
    public List<string> Volumes { get; set; } = new();

    [YamlMember(Alias = "build")]
    public Dictionary<string, object?>? Build { get; set; }

    [YamlMember(Alias = "compose-file")]
    public string? ComposeFile { get; set; }

    [YamlMember(Alias = "os")]
    public string? Os { get; set; }

    [YamlIgnore]
    public List<string> Ports => PortsRaw
        .Select(p => p?.ToString() ?? string.Empty)
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .ToList();
}

public sealed class DekomposeSecretDefinition
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    [YamlMember(Alias = "type")]
    public string Type { get; set; } = "literal";

    [YamlMember(Alias = "options")]
    public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
