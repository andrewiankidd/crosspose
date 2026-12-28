using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Crosspose.Core.Kubernetes;

/// <summary>
/// The manifest of a dekompose output that targets Kubernetes: <c>kubernetes/crosspose.kubernetes.yml</c>.
/// <c>crosspose up</c> installs <see cref="Chart"/> with helm on minikube instead of running compose files.
/// </summary>
public sealed class KubernetesBundle
{
    public const string Folder = "kubernetes";
    public const string ManifestFileName = "crosspose.kubernetes.yml";

    [YamlMember(Alias = "release")]
    public string Release { get; set; } = string.Empty;

    /// <summary>The chart's in-cluster URLs name this namespace (service.namespace.svc), so the release goes there.</summary>
    [YamlMember(Alias = "namespace")]
    public string Namespace { get; set; } = "default";

    /// <summary>Packaged chart, relative to the kubernetes folder.</summary>
    [YamlMember(Alias = "chart")]
    public string Chart { get; set; } = string.Empty;

    /// <summary>Values files in helm order (later wins), relative to the kubernetes folder.</summary>
    [YamlMember(Alias = "values")]
    public List<string> Values { get; set; } = new();

    [YamlMember(Alias = "set")]
    public List<string> Set { get; set; } = new();

    /// <summary>Objects applied before the chart: infra, the secrets the chart reads, and alias Services. Relative to the kubernetes folder.</summary>
    [YamlMember(Alias = "cluster")]
    public List<string> Cluster { get; set; } = new();

    /// <summary>Objects that hold data (infra volume claims): applied with the cluster objects, kept by down like compose volumes.</summary>
    [YamlMember(Alias = "persistent")]
    public List<string> Persistent { get; set; } = new();

    [YamlMember(Alias = "controllers")]
    public List<KubernetesController> Controllers { get; set; } = new();

    /// <summary>Custom kinds the chart renders; a kind no controller serves gets a placeholder CRD so the install is accepted.</summary>
    [YamlMember(Alias = "kinds")]
    public List<KubernetesKind> Kinds { get; set; } = new();

    /// <summary>Labels the chart's pods select nodes by (cloud node pools); the single local node gets them all.</summary>
    [YamlMember(Alias = "node-labels")]
    public Dictionary<string, string> NodeLabels { get; set; } = new(StringComparer.Ordinal);

    [YamlMember(Alias = "builds")]
    public List<KubernetesImageBuild> Builds { get; set; } = new();

    /// <summary>Names a browser on the host and pods in the cluster both use; resolved in cluster DNS and forwarded from the distro.</summary>
    [YamlMember(Alias = "host-names")]
    public List<KubernetesHostName> HostNames { get; set; } = new();

    /// <summary>Literal URL prefixes replaced in the rendered chart at install (helm post-renderer), as compose rewrites env from local-service-match.</summary>
    [YamlMember(Alias = "url-rewrites")]
    public List<KubernetesUrlRewrite> UrlRewrites { get; set; } = new();

    public static string ManifestPath(string bundleDirectory) => Path.Combine(bundleDirectory, Folder, ManifestFileName);

    public static bool IsBundle(string? directory) => !string.IsNullOrWhiteSpace(directory) && File.Exists(ManifestPath(directory));

    public static KubernetesBundle Load(string bundleDirectory)
    {
        var yaml = File.ReadAllText(ManifestPath(bundleDirectory));
        return new DeserializerBuilder().WithNamingConvention(NullNamingConvention.Instance).IgnoreUnmatchedProperties().Build()
            .Deserialize<KubernetesBundle>(yaml) ?? new KubernetesBundle();
    }

    public void Save(string bundleDirectory)
    {
        var path = ManifestPath(bundleDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new SerializerBuilder().WithNamingConvention(NullNamingConvention.Instance)
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitEmptyCollections | DefaultValuesHandling.OmitNull).Build().Serialize(this));
    }

    private static readonly Regex Interpolation = new(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:(?<op>:?-)(?<default>[^}]*))?\}|\$\$", RegexOptions.Compiled);

    /// <summary>Expands compose-style <c>${NAME}</c>, <c>${NAME:-default}</c> and <c>${NAME-default}</c> from the environment; <c>$$</c> becomes <c>$</c>.</summary>
    public static string Interpolate(string text, Func<string, string?> lookup) =>
        Interpolation.Replace(text, m =>
        {
            if (m.Value == "$$") return "$";
            var value = lookup(m.Groups["name"].Value);
            if (!m.Groups["op"].Success) return value ?? string.Empty;
            var useDefault = m.Groups["op"].Value == ":-" ? string.IsNullOrEmpty(value) : value is null;
            return useDefault ? m.Groups["default"].Value : value!;
        });
}

public sealed class KubernetesController
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    [YamlMember(Alias = "namespace")]
    public string Namespace { get; set; } = string.Empty;

    [YamlMember(Alias = "manifest")]
    public string Manifest { get; set; } = string.Empty;
}

public sealed class KubernetesKind
{
    [YamlMember(Alias = "apiVersion")]
    public string ApiVersion { get; set; } = string.Empty;

    [YamlMember(Alias = "kind")]
    public string Kind { get; set; } = string.Empty;

    [YamlIgnore]
    public string Group => ApiVersion.Contains('/') ? ApiVersion[..ApiVersion.IndexOf('/')] : string.Empty;

    [YamlIgnore]
    public string Version => ApiVersion.Contains('/') ? ApiVersion[(ApiVersion.IndexOf('/') + 1)..] : ApiVersion;

    /// <summary>Lower-case plural the API server uses for the kind (Policy → policies, Class → classes).</summary>
    [YamlIgnore]
    public string Plural
    {
        get
        {
            var k = Kind.ToLowerInvariant();
            if (k.EndsWith('y') && k.Length > 1 && !"aeiou".Contains(k[^2])) return k[..^1] + "ies";
            if (k.EndsWith('s') || k.EndsWith('x') || k.EndsWith("ch") || k.EndsWith("sh")) return k + "es";
            return k + "s";
        }
    }

    /// <summary>A CRD that accepts any object of this kind; nothing acts on it.</summary>
    public string PlaceholderCrd() => $"""
        apiVersion: apiextensions.k8s.io/v1
        kind: CustomResourceDefinition
        metadata:
          name: {Plural}.{Group}
          labels:
            app.kubernetes.io/managed-by: crosspose
        spec:
          group: {Group}
          scope: Namespaced
          names:
            kind: {Kind}
            plural: {Plural}
            singular: {Kind.ToLowerInvariant()}
            listKind: {Kind}List
          versions:
          - name: {Version}
            served: true
            storage: true
            schema:
              openAPIV3Schema:
                type: object
                x-kubernetes-preserve-unknown-fields: true
        """;
}

public sealed class KubernetesImageBuild
{
    /// <summary>Tag the image gets inside minikube; workloads use it with imagePullPolicy Never.</summary>
    [YamlMember(Alias = "image")]
    public string Image { get; set; } = string.Empty;

    /// <summary>Build context folder, relative to the kubernetes folder; holds the Dockerfile.</summary>
    [YamlMember(Alias = "context")]
    public string Context { get; set; } = string.Empty;
}

public sealed class KubernetesUrlRewrite
{
    [YamlMember(Alias = "from")]
    public string From { get; set; } = string.Empty;

    [YamlMember(Alias = "to")]
    public string To { get; set; } = string.Empty;

    /// <summary>Env var names the rewrite is limited to (a dekompose url-override with env); empty applies it everywhere.</summary>
    [YamlMember(Alias = "env")]
    public List<string> Env { get; set; } = new();
}

public sealed class KubernetesHostName
{
    [YamlMember(Alias = "name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Service in the release namespace that answers the name.</summary>
    [YamlMember(Alias = "service")]
    public string Service { get; set; } = string.Empty;

    [YamlMember(Alias = "ports")]
    public List<int> Ports { get; set; } = new();
}
