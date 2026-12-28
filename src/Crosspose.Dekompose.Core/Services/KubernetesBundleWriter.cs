using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Crosspose.Core.Configuration;
using Crosspose.Core.Kubernetes;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;

namespace Crosspose.Dekompose.Core.Services;

public sealed record KubernetesBundleInputs(
    string RenderedManifestPath,
    string ComposeDirectory,
    string BundleDirectory,
    string PackagedChartPath,
    string Release,
    IReadOnlyList<string> ValuesFiles,
    IReadOnlyList<string> SetValues,
    IReadOnlyList<DekomposeRuleSet> RuleSets,
    IReadOnlyDictionary<(string Secret, string Key), string> SecretKeys,
    IReadOnlyCollection<string> SecretFiles);

/// <summary>
/// Writes the <c>kubernetes/</c> folder of a dekompose output that targets Kubernetes. The chart is installed as it is;
/// the compose translation of the same render supplies what a local cluster lacks: infra, the secrets the chart reads
/// (normally synced from a vault), and Services under the compose names that the local values use.
/// </summary>
public sealed class KubernetesBundleWriter
{
    public const string LocalImagePrefix = "crosspose.local/";

    private static readonly HashSet<string> BuiltInGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "apps", "batch", "policy", "autoscaling", "networking.k8s.io", "rbac.authorization.k8s.io", "storage.k8s.io",
        "apiextensions.k8s.io", "admissionregistration.k8s.io", "scheduling.k8s.io", "coordination.k8s.io", "discovery.k8s.io",
        "certificates.k8s.io", "node.k8s.io", "flowcontrol.apiserver.k8s.io", "events.k8s.io", "apiregistration.k8s.io"
    };

    private static readonly HashSet<string> PodKinds = new(StringComparer.OrdinalIgnoreCase) { "Deployment", "StatefulSet", "DaemonSet", "Job", "Rollout", "ReplicaSet" };

    private readonly ILogger _logger;

    public KubernetesBundleWriter(ILogger logger) => _logger = logger;

    public KubernetesBundle Write(KubernetesBundleInputs inputs)
    {
        var root = Path.Combine(inputs.BundleDirectory, KubernetesBundle.Folder);
        Directory.CreateDirectory(root);
        var documents = LoadDocuments(inputs.RenderedManifestPath);

        var bundle = new KubernetesBundle
        {
            Release = inputs.Release,
            Chart = CopyInto(inputs.PackagedChartPath, Path.Combine(root, "chart"), root),
            Set = inputs.SetValues.ToList()
        };

        var valuesDir = Path.Combine(root, "values");
        Directory.CreateDirectory(valuesDir);
        var index = 1;
        foreach (var file in inputs.ValuesFiles)
        {
            var target = Path.Combine(valuesDir, $"{index++:00}-{Path.GetFileName(file)}");
            File.Copy(file, target, overwrite: true);
            bundle.Values.Add(Relative(root, target));
        }
        var kubernetesValues = new Dictionary<string, object?>();
        foreach (var values in inputs.RuleSets.Select(r => r.Kubernetes?.Values).Where(v => v is { Count: > 0 }))
            MergeInto(kubernetesValues, values!);
        if (kubernetesValues.Count > 0)
        {
            var target = Path.Combine(valuesDir, $"{index:00}-kubernetes.yaml");
            File.WriteAllText(target, new SerializerBuilder().Build().Serialize(kubernetesValues));
            bundle.Values.Add(Relative(root, target));
        }

        var clusterDir = Path.Combine(root, "cluster");
        Directory.CreateDirectory(clusterDir);

        var chartSecrets = documents.Where(d => Kind(d) == "Secret").Select(d => Name(d)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var secrets = BuildSecrets(documents, inputs, chartSecrets);
        bundle.Cluster.Add(WriteList(clusterDir, "secrets.json", secrets, root));

        var claims = new List<JsonObject>();
        var infraResources = new Dictionary<string, DekomposeKubernetesInfra>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, resources) in inputs.RuleSets.Select(r => r.Kubernetes).Where(k => k is not null).SelectMany(k => k!.Infra))
            infraResources.TryAdd(name, resources);
        var infra = BuildInfra(inputs.ComposeDirectory, root, bundle, claims, infraResources);
        if (claims.Count > 0) bundle.Persistent.Add(WriteList(clusterDir, "volumes.json", claims, root));
        bundle.Cluster.Add(WriteList(clusterDir, "infra.json", infra, root));

        var chartServices = documents.Where(d => Kind(d) == "Service").Select(d => Name(d)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (aliases, servicePorts) = BuildAliasServices(documents, inputs.ComposeDirectory, chartServices, inputs.Release);
        bundle.Cluster.Add(WriteList(clusterDir, "aliases.json", aliases, root));

        bundle.HostNames = BuildHostNames(inputs.RuleSets, servicePorts);
        bundle.UrlRewrites = BuildUrlRewrites(File.ReadAllText(inputs.RenderedManifestPath), documents, inputs.RuleSets);
        bundle.NodeLabels = BuildNodeLabels(documents);

        foreach (var controller in inputs.RuleSets.Select(r => r.Kubernetes).Where(k => k is not null).SelectMany(k => k!.Controllers))
        {
            if (bundle.Controllers.Any(c => c.Name.Equals(controller.Name, StringComparison.OrdinalIgnoreCase))) continue;
            bundle.Controllers.Add(new KubernetesController { Name = controller.Name, Namespace = controller.Namespace, Manifest = controller.Manifest });
        }

        bundle.Kinds = documents
            .Select(d => (ApiVersion: GetString(d, "apiVersion") ?? string.Empty, Kind: Kind(d)))
            .Where(k => k.ApiVersion.Length > 0 && k.Kind.Length > 0 && !BuiltInGroups.Contains(k.ApiVersion.Contains('/') ? k.ApiVersion[..k.ApiVersion.IndexOf('/')] : string.Empty))
            .Distinct()
            .OrderBy(k => k.ApiVersion, StringComparer.Ordinal).ThenBy(k => k.Kind, StringComparer.Ordinal)
            .Select(k => new KubernetesKind { ApiVersion = k.ApiVersion, Kind = k.Kind })
            .ToList();

        bundle.Save(inputs.BundleDirectory);
        _logger.LogInformation("Wrote Kubernetes bundle {Path}: {Secrets} secrets, {Infra} infra objects, {Aliases} alias Services, {Kinds} custom kinds.",
            KubernetesBundle.ManifestPath(inputs.BundleDirectory), secrets.Count, infra.Count, aliases.Count, bundle.Kinds.Count);
        return bundle;
    }

    private List<JsonObject> BuildSecrets(IReadOnlyList<Dictionary<string, object?>> documents, KubernetesBundleInputs inputs, HashSet<string> chartSecrets)
    {
        var keyRefs = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        var fileSecrets = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var pod in documents.Where(d => PodKinds.Contains(Kind(d))).Select(PodSpec).Where(p => p is not null))
        {
            foreach (var container in Containers(pod!))
            {
                foreach (var env in Sequence(container, "env").OfType<Dictionary<string, object?>>())
                {
                    if (GetMap(env, "valueFrom", "secretKeyRef") is not { } secretRef) continue;
                    var name = GetString(secretRef, "name");
                    var key = GetString(secretRef, "key");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(key) || chartSecrets.Contains(name)) continue;
                    if (!keyRefs.TryGetValue(name, out var keys)) keyRefs[name] = keys = new(StringComparer.Ordinal);
                    if (inputs.SecretKeys.TryGetValue((name, key), out var value))
                    {
                        keys[key] = value;
                    }
                    else if (!keys.ContainsKey(key))
                    {
                        _logger.LogWarning("event=dekompose.kubernetes.secret_unresolved secret={Secret} key={Key} No secret-key-refs entry resolves it; the key is created empty.", name, key);
                        keys[key] = string.Empty;
                    }
                }
            }
            foreach (var volume in Sequence(pod!, "volumes").OfType<Dictionary<string, object?>>())
            {
                var name = GetMap(volume, "secret") is { } secret ? GetString(secret, "secretName") : null;
                if (!string.IsNullOrWhiteSpace(name) && !chartSecrets.Contains(name)) fileSecrets.Add(name);
            }
        }

        var result = new List<JsonObject>();
        foreach (var (name, keys) in keyRefs)
        {
            if (fileSecrets.Contains(name)) continue;
            var data = new JsonObject();
            foreach (var (key, value) in keys) data[key] = value;
            result.Add(Object("v1", "Secret", name, new JsonObject { ["type"] = "Opaque", ["stringData"] = data }));
        }
        foreach (var name in fileSecrets)
        {
            var data = new JsonObject();
            var dir = Path.Combine(inputs.ComposeDirectory, "secrets", name);
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                    data[Path.GetFileName(file)] = Convert.ToBase64String(File.ReadAllBytes(file));
            }
            if (keyRefs.TryGetValue(name, out var keys))
            {
                foreach (var (key, value) in keys) data[key] = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
            }
            if (data.Count == 0)
                _logger.LogWarning("event=dekompose.kubernetes.secret_file_unresolved secret={Secret} No secret-key-refs file entry resolves it; the Secret is created empty.", name);
            result.Add(Object("v1", "Secret", name, new JsonObject { ["type"] = "Opaque", ["data"] = data }));
        }
        return result;
    }

    private List<JsonObject> BuildInfra(string composeDirectory, string root, KubernetesBundle bundle, List<JsonObject> claims, IReadOnlyDictionary<string, DekomposeKubernetesInfra> resources)
    {
        var result = new List<JsonObject>();
        var deserializer = new DeserializerBuilder().Build();
        foreach (var file in Directory.EnumerateFiles(composeDirectory, "docker-compose.*.infra.yml").OrderBy(f => f, StringComparer.Ordinal))
        {
            var compose = deserializer.Deserialize<Dictionary<object, object?>>(File.ReadAllText(file));
            if (compose?.GetValueOrDefault("services") is not Dictionary<object, object?> services) continue;
            foreach (var (nameObj, defObj) in services)
            {
                if (nameObj?.ToString() is not { } name || defObj is not Dictionary<object, object?> def) continue;
                var image = def.GetValueOrDefault("image")?.ToString();
                var pullPolicy = "IfNotPresent";
                if (def.GetValueOrDefault("build") is Dictionary<object, object?> build)
                {
                    var dockerfile = Path.Combine(composeDirectory, build.GetValueOrDefault("dockerfile")?.ToString() ?? "Dockerfile");
                    if (!File.Exists(dockerfile))
                    {
                        _logger.LogWarning("event=dekompose.kubernetes.infra_build_missing infra={Infra} dockerfile={Dockerfile}", name, dockerfile);
                        continue;
                    }
                    var context = Path.Combine(root, "build", name);
                    Directory.CreateDirectory(context);
                    File.Copy(dockerfile, Path.Combine(context, "Dockerfile"), overwrite: true);
                    image = $"{LocalImagePrefix}{name}:latest";
                    pullPolicy = "Never";
                    bundle.Builds.Add(new KubernetesImageBuild { Image = image, Context = Relative(root, context) });
                }
                if (string.IsNullOrWhiteSpace(image))
                {
                    _logger.LogWarning("event=dekompose.kubernetes.infra_image_missing infra={Infra}", name);
                    continue;
                }

                var ports = ContainerPorts(def.GetValueOrDefault("ports"));
                var container = new JsonObject
                {
                    ["name"] = name,
                    ["image"] = image,
                    ["imagePullPolicy"] = pullPolicy,
                    ["env"] = new JsonArray(EnvList(def.GetValueOrDefault("environment")).Select(kv => (JsonNode)new JsonObject { ["name"] = kv.Key, ["value"] = kv.Value }).ToArray()),
                    ["ports"] = new JsonArray(ports.Select(p => (JsonNode)new JsonObject { ["containerPort"] = p }).ToArray())
                };
                if (CommandArgs(def.GetValueOrDefault("command")) is { Count: > 0 } args)
                    container["args"] = new JsonArray(args.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray());
                if (Probe(def.GetValueOrDefault("healthcheck")) is { } probe)
                    container["readinessProbe"] = probe;
                if (resources.TryGetValue(name, out var limits) && (limits.Memory is { Length: > 0 } || limits.Cpu is { Length: > 0 }))
                {
                    var limit = new JsonObject();
                    var request = new JsonObject();
                    if (limits.Memory is { Length: > 0 } memory) { limit["memory"] = memory; request["memory"] = memory; }
                    if (limits.Cpu is { Length: > 0 } cpu) limit["cpu"] = cpu;
                    container["resources"] = new JsonObject { ["limits"] = limit, ["requests"] = request };
                }

                var podVolumes = new JsonArray();
                var mounts = new JsonArray();
                foreach (var entry in (def.GetValueOrDefault("volumes") as List<object?> ?? []).Select(v => v?.ToString() ?? string.Empty))
                {
                    if (NamedVolume(entry) is not { } volume)
                    {
                        _logger.LogWarning("event=dekompose.kubernetes.infra_mount_skipped infra={Infra} mount={Mount} Only named volumes carry over to the cluster.", name, entry);
                        continue;
                    }
                    var claim = ClaimName(volume.Name);
                    if (!claims.Any(c => c["metadata"]?["name"]?.GetValue<string>() == claim))
                        claims.Add(Object("v1", "PersistentVolumeClaim", claim, new JsonObject
                        {
                            ["spec"] = new JsonObject
                            {
                                ["accessModes"] = new JsonArray("ReadWriteOnce"),
                                ["resources"] = new JsonObject { ["requests"] = new JsonObject { ["storage"] = "10Gi" } }
                            }
                        }));
                    if (podVolumes.Any(v => v?["name"]?.GetValue<string>() == claim)) continue;
                    podVolumes.Add(new JsonObject { ["name"] = claim, ["persistentVolumeClaim"] = new JsonObject { ["claimName"] = claim } });
                    mounts.Add(new JsonObject { ["name"] = claim, ["mountPath"] = volume.Path, ["readOnly"] = volume.ReadOnly });
                }
                if (mounts.Count > 0) container["volumeMounts"] = mounts;
                var podSpec = new JsonObject { ["containers"] = new JsonArray(container) };
                if (podVolumes.Count > 0) podSpec["volumes"] = podVolumes;

                var labels = new JsonObject { ["app.kubernetes.io/name"] = name, ["app.kubernetes.io/managed-by"] = "crosspose" };
                result.Add(Object("apps/v1", "Deployment", name, new JsonObject
                {
                    ["spec"] = new JsonObject
                    {
                        ["replicas"] = 1,
                        ["strategy"] = new JsonObject { ["type"] = "Recreate" },
                        ["selector"] = new JsonObject { ["matchLabels"] = labels.DeepClone() },
                        ["template"] = new JsonObject
                        {
                            ["metadata"] = new JsonObject { ["labels"] = labels.DeepClone() },
                            ["spec"] = podSpec
                        }
                    }
                }, labels.DeepClone().AsObject()));
                if (ports.Count > 0)
                    result.Add(ServiceFor(name, labels, ports));
            }
        }
        return result;
    }

    private (List<JsonObject> Aliases, Dictionary<string, List<int>> ServicePorts) BuildAliasServices(
        IReadOnlyList<Dictionary<string, object?>> documents, string composeDirectory, HashSet<string> chartServices, string release)
    {
        var aliases = new List<JsonObject>();
        var servicePorts = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var reportPath = Path.Combine(composeDirectory, "conversion-report.yaml");
        if (!File.Exists(reportPath)) return (aliases, servicePorts);

        var report = new DeserializerBuilder().Build().Deserialize<Dictionary<object, object?>>(File.ReadAllText(reportPath));
        if (report?.GetValueOrDefault("converted") is not List<object?> converted) return (aliases, servicePorts);

        foreach (var entry in converted.OfType<Dictionary<object, object?>>())
        {
            var serviceName = entry.GetValueOrDefault("serviceName")?.ToString();
            var kind = entry.GetValueOrDefault("kind")?.ToString() ?? string.Empty;
            var resource = entry.GetValueOrDefault("resource")?.ToString();
            var containerName = entry.GetValueOrDefault("container")?.ToString();
            if (string.IsNullOrWhiteSpace(serviceName) || string.IsNullOrWhiteSpace(resource) || kind.Equals("Job", StringComparison.OrdinalIgnoreCase)) continue;

            var workload = documents.FirstOrDefault(d => Kind(d).Equals(kind, StringComparison.OrdinalIgnoreCase) && Name(d).Equals(resource, StringComparison.OrdinalIgnoreCase));
            if (workload is null || PodSpec(workload) is not { } pod) continue;
            var container = Containers(pod).FirstOrDefault(c => string.Equals(GetString(c, "name"), containerName, StringComparison.Ordinal));
            var ports = container is null ? new List<int>() : Sequence(container, "ports").OfType<Dictionary<string, object?>>()
                .Select(p => GetInt(p, "containerPort")).Where(p => p.HasValue).Select(p => p!.Value).Distinct().ToList();
            if (ports.Count == 0) continue;
            servicePorts[serviceName] = ports;
            if (chartServices.Contains(serviceName)) continue;

            if (GetMap(workload, "spec", "template", "metadata", "labels") is not { Count: > 0 } podLabels)
            {
                _logger.LogWarning("event=dekompose.kubernetes.alias_no_labels service={Service} resource={Resource}", serviceName, resource);
                continue;
            }
            var selector = new JsonObject();
            // The render used dekompose's own release name; the installed pods carry the bundle's.
            foreach (var (k, v) in podLabels) selector[k] = ReleaseLabels.Contains(k) ? release : v?.ToString();
            aliases.Add(ServiceFor(serviceName, selector, ports));
        }
        return (aliases, servicePorts);
    }

    /// <summary>
    /// local-service-match URLs in the render (https://&lt;env&gt;-svc-&lt;name&gt;.&lt;domain&gt;) pointed at the chart's Service &lt;name&gt;, as
    /// compose's --remap-ports does for env. The chart builds these URLs in templates, so they are replaced in the rendered
    /// output at install (helm post-renderer), not in values.
    /// </summary>
    internal List<KubernetesUrlRewrite> BuildUrlRewrites(string manifest, IReadOnlyList<Dictionary<string, object?>> documents, IReadOnlyList<DekomposeRuleSet> ruleSets)
    {
        var servicePorts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in documents.Where(d => Kind(d) == "Service"))
        {
            var spec = GetMap(service, "spec");
            var port = spec is null ? null : Sequence(spec, "ports").OfType<Dictionary<string, object?>>().Select(p => GetInt(p, "port")).FirstOrDefault(p => p.HasValue);
            if (port is { } value) servicePorts.TryAdd(Name(service), value);
        }
        // An Istio VirtualService names the Service behind each external host: its first route's destination.
        var virtualHosts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vs in documents.Where(d => Kind(d) == "VirtualService"))
        {
            var spec = GetMap(vs, "spec");
            if (spec is null) continue;
            var destination = Sequence(spec, "http").OfType<Dictionary<string, object?>>()
                .SelectMany(h => Sequence(h, "route").OfType<Dictionary<string, object?>>())
                .Select(r => GetMap(r, "destination")).FirstOrDefault(d => d is not null);
            var target = destination is null ? null : GetString(destination, "host")?.Split('.')[0];
            if (string.IsNullOrWhiteSpace(target)) continue;
            var port = destination is not null && GetMap(destination, "port") is { } portMap ? GetInt(portMap, "number") : null;
            if (port is null && servicePorts.TryGetValue(target, out var servicePort)) port = servicePort;
            if (port is null) continue;
            foreach (var host in Sequence(spec, "hosts").Select(h => h?.ToString()).Where(h => !string.IsNullOrWhiteSpace(h)))
                virtualHosts.TryAdd(host!, $"http://{target.ToLowerInvariant()}:{port}");
        }
        var result = new List<KubernetesUrlRewrite>();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in ruleSets.SelectMany(r => r.LocalServiceMatch).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ComposeGenerator.BuildServiceGlobRegex(pattern) is not { } regex) continue;
            foreach (System.Text.RegularExpressions.Match match in regex.Matches(manifest))
            {
                var path = match.Groups["path"];
                var from = path.Success ? match.Value[..(path.Index - match.Index)] : match.Value;
                if (result.Any(r => r.From.Equals(from, StringComparison.Ordinal))) continue;
                var service = match.Groups["svc"].Value;
                var host = from[(from.IndexOf("://", StringComparison.Ordinal) + 3)..];
                if (virtualHosts.TryGetValue(host, out var routed))
                    result.Add(new KubernetesUrlRewrite { From = from, To = routed });
                else if (servicePorts.TryGetValue(service, out var port))
                    result.Add(new KubernetesUrlRewrite { From = from, To = $"http://{service.ToLowerInvariant()}:{port}" });
                else if (missing.Add(from))
                {
                    result.Add(new KubernetesUrlRewrite { From = from, To = NotDeployed });
                    _logger.LogInformation("event=dekompose.kubernetes.url_rewrite_no_service url={Url} service={Service} The chart has no Service by that name in this profile; the URL becomes {NotDeployed}, as in compose.", from, service, NotDeployed);
                }
            }
        }
        // In-cluster URLs of a Service outside the profile are unreachable too, as compose treats them.
        foreach (System.Text.RegularExpressions.Match match in ClusterUrl.Matches(manifest))
        {
            if (servicePorts.ContainsKey(match.Groups["svc"].Value) || !missing.Add(match.Value)) continue;
            result.Add(new KubernetesUrlRewrite { From = match.Value, To = NotDeployed });
            _logger.LogInformation("event=dekompose.kubernetes.url_rewrite_no_service url={Url} service={Service} The chart has no Service by that name in this profile; the URL becomes {NotDeployed}, as in compose.", match.Value, match.Groups["svc"].Value, NotDeployed);
        }
        var ordered = result.OrderByDescending(r => r.From.Length).ToList();
        // url-overrides limited to env names apply after, to the rewritten values, as compose applies them.
        foreach (var o in ruleSets.SelectMany(r => r.UrlOverrides).Where(o => !string.IsNullOrEmpty(o.From) && o.Env.Count > 0))
            ordered.Add(new KubernetesUrlRewrite { From = o.From, To = o.To ?? string.Empty, Env = o.Env.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).ToList() });
        return ordered;
    }

    private const string NotDeployed = "http://not-deployed";

    private static readonly System.Text.RegularExpressions.Regex ClusterUrl = new(@"https?://(?<svc>[A-Za-z0-9-]+)\.default\.svc\.cluster\.local(?::\d+(?![0-9]))?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ReleaseLabels = new(StringComparer.Ordinal) { "app.kubernetes.io/instance", "release" };

    private static readonly HashSet<string> NodeOwnLabels = new(StringComparer.Ordinal)
    {
        "kubernetes.io/os", "kubernetes.io/arch", "kubernetes.io/hostname", "beta.kubernetes.io/os", "beta.kubernetes.io/arch"
    };

    /// <summary>
    /// Labels the rendered pods need a node to carry: node selectors, required node affinity (In takes its first value,
    /// Exists takes "true") and topology spread keys. Cloud node pools carry them; the single local node gets them all.
    /// </summary>
    private Dictionary<string, string> BuildNodeLabels(IReadOnlyList<Dictionary<string, object?>> documents)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string key, string value)
        {
            if (NodeOwnLabels.Contains(key)) return;
            if (labels.TryGetValue(key, out var existing))
            {
                if (existing != value)
                    _logger.LogWarning("event=dekompose.kubernetes.node_label_conflict label={Label} kept={Kept} skipped={Skipped} One local node cannot carry both values; pods asking for the other stay Pending.", key, existing, value);
                return;
            }
            labels[key] = value;
        }

        foreach (var pod in documents.Where(d => PodKinds.Contains(Kind(d))).Select(PodSpec).Where(p => p is not null))
        {
            foreach (var (key, value) in GetMap(pod!, "nodeSelector") ?? new Dictionary<string, object?>())
                Add(key, value?.ToString() ?? string.Empty);

            var required = GetMap(pod!, "affinity", "nodeAffinity", "requiredDuringSchedulingIgnoredDuringExecution");
            foreach (var term in (required is null ? Enumerable.Empty<object?>() : Sequence(required, "nodeSelectorTerms")).OfType<Dictionary<string, object?>>().Take(1))
            {
                foreach (var expr in Sequence(term, "matchExpressions").OfType<Dictionary<string, object?>>())
                {
                    var key = GetString(expr, "key");
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    switch (GetString(expr, "operator"))
                    {
                        case "In" when Sequence(expr, "values").FirstOrDefault()?.ToString() is { } first:
                            Add(key, first);
                            break;
                        case "Exists":
                            Add(key, "true");
                            break;
                    }
                }
            }

            foreach (var constraint in Sequence(pod!, "topologySpreadConstraints").OfType<Dictionary<string, object?>>())
            {
                if (GetString(constraint, "topologyKey") is { Length: > 0 } key)
                    Add(key, "crosspose");
            }
        }
        return labels;
    }

    private static void MergeInto(Dictionary<string, object?> target, Dictionary<string, object?> source)
    {
        foreach (var (key, raw) in source)
        {
            var value = raw is Dictionary<object, object?> nested ? nested.ToDictionary(kv => kv.Key.ToString()!, kv => kv.Value) : raw;
            if (value is Dictionary<string, object?> map && target.GetValueOrDefault(key) is Dictionary<string, object?> existing)
                MergeInto(existing, map);
            else
                target[key] = value is Dictionary<string, object?> m ? new Dictionary<string, object?>(m) : value;
        }
    }

    private List<KubernetesHostName> BuildHostNames(IReadOnlyList<DekomposeRuleSet> ruleSets, Dictionary<string, List<int>> servicePorts)
    {
        var result = new List<KubernetesHostName>();
        foreach (var rule in ruleSets)
        {
            foreach (var (service, rawName) in rule.HostNames)
            {
                var (name, port) = ComposeGenerator.SplitHostName(rawName);
                if (result.Any(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                var ports = port is { } own ? new List<int> { own } : servicePorts.GetValueOrDefault(service) ?? new List<int>();
                result.Add(new KubernetesHostName { Name = name, Service = service, Ports = ports });
            }
            foreach (var (service, names) in rule.NetworkAliases)
            {
                foreach (var name in names.Where(n => !result.Any(h => h.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
                    result.Add(new KubernetesHostName { Name = name, Service = service });
            }
        }
        foreach (var missing in result.Where(h => !servicePorts.ContainsKey(h.Service)))
            _logger.LogWarning("event=dekompose.kubernetes.host_name_no_service name={Name} service={Service} No converted service by that name exposes a port.", missing.Name, missing.Service);
        return result;
    }

    internal static (string Name, string Path, bool ReadOnly)? NamedVolume(string entry)
    {
        var parts = entry.Split(':');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[0].IndexOfAny(['/', '\\', '.', '~', '$']) >= 0 || !parts[1].StartsWith('/')) return null;
        return (parts[0], parts[1], parts.Length > 2 && parts[2].Split(',').Contains("ro"));
    }

    internal static string ClaimName(string volume)
    {
        var name = new string(volume.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return name.Length == 0 ? "data" : name;
    }

    private static JsonObject ServiceFor(string name, JsonObject selector, IReadOnlyList<int> ports) =>
        Object("v1", "Service", name, new JsonObject
        {
            ["spec"] = new JsonObject
            {
                ["selector"] = selector.DeepClone(),
                ["ports"] = new JsonArray(ports.Select(p => (JsonNode)new JsonObject { ["name"] = $"p{p}", ["port"] = p, ["targetPort"] = p }).ToArray())
            }
        }, new JsonObject { ["app.kubernetes.io/managed-by"] = "crosspose" });

    private static JsonObject Object(string apiVersion, string kind, string name, JsonObject body, JsonObject? labels = null)
    {
        var obj = new JsonObject
        {
            ["apiVersion"] = apiVersion,
            ["kind"] = kind,
            ["metadata"] = new JsonObject { ["name"] = name, ["labels"] = labels ?? new JsonObject { ["app.kubernetes.io/managed-by"] = "crosspose" } }
        };
        foreach (var (k, v) in body) obj[k] = v?.DeepClone();
        return obj;
    }

    private static JsonObject? Probe(object? healthcheck)
    {
        if (healthcheck is not Dictionary<object, object?> hc || hc.GetValueOrDefault("test") is not List<object?> test || test.Count < 2) return null;
        var mode = test[0]?.ToString();
        var parts = test.Skip(1).Select(t => (t?.ToString() ?? string.Empty).Replace("$$", "$")).ToList();
        List<string> command = mode switch
        {
            "CMD-SHELL" => ["sh", "-c", string.Join(' ', parts)],
            "CMD" => parts,
            _ => []
        };
        if (command.Count == 0) return null;
        return new JsonObject
        {
            ["exec"] = new JsonObject { ["command"] = new JsonArray(command.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()) },
            ["initialDelaySeconds"] = Seconds(hc.GetValueOrDefault("start_period"), 0),
            ["periodSeconds"] = Seconds(hc.GetValueOrDefault("interval"), 10),
            ["timeoutSeconds"] = Seconds(hc.GetValueOrDefault("timeout"), 5),
            ["failureThreshold"] = int.TryParse(hc.GetValueOrDefault("retries")?.ToString(), out var r) ? r : 3
        };
    }

    private static int Seconds(object? value, int fallback)
    {
        var text = value?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var m = Regex.Match(text, @"^(?:(\d+)m)?(?:(\d+)s)?$");
        if (!m.Success) return fallback;
        var minutes = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0;
        var seconds = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
        return Math.Max(1, minutes * 60 + seconds);
    }

    private static List<int> ContainerPorts(object? ports) =>
        (ports as List<object?> ?? new List<object?>())
            .Select(p => p?.ToString() ?? string.Empty)
            .Select(p => p.Contains(':') ? p[(p.LastIndexOf(':') + 1)..] : p)
            .Select(p => p.Split('/')[0])
            .Select(p => int.TryParse(p, out var n) ? n : 0)
            .Where(p => p > 0).Distinct().ToList();

    private static IEnumerable<KeyValuePair<string, string>> EnvList(object? environment) => environment switch
    {
        Dictionary<object, object?> map => map.Select(kv => new KeyValuePair<string, string>(kv.Key.ToString()!, kv.Value?.ToString() ?? string.Empty)),
        List<object?> list => list.Select(i => i?.ToString() ?? string.Empty).Where(i => i.Length > 0)
            .Select(i => i.Contains('=') ? new KeyValuePair<string, string>(i[..i.IndexOf('=')], i[(i.IndexOf('=') + 1)..]) : new KeyValuePair<string, string>(i, string.Empty)),
        _ => []
    };

    /// <summary>Compose <c>command</c> replaces the image's CMD, as Kubernetes <c>args</c> does; a string is split like a shell would.</summary>
    internal static List<string> CommandArgs(object? command)
    {
        if (command is List<object?> list) return list.Select(i => i?.ToString() ?? string.Empty).ToList();
        var text = command?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return new List<string>();
        var result = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var inToken = false;
        foreach (var ch in text)
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null; else current.Append(ch);
                continue;
            }
            if (ch is '"' or '\'') { quote = ch; inToken = true; continue; }
            if (char.IsWhiteSpace(ch))
            {
                if (inToken) { result.Add(current.ToString()); current.Clear(); inToken = false; }
                continue;
            }
            current.Append(ch);
            inToken = true;
        }
        if (inToken) result.Add(current.ToString());
        return result;
    }

    private static string WriteList(string directory, string fileName, List<JsonObject> items, string root)
    {
        var path = Path.Combine(directory, fileName);
        var list = new JsonObject { ["apiVersion"] = "v1", ["kind"] = "List", ["items"] = new JsonArray(items.Select(i => (JsonNode)i).ToArray()) };
        File.WriteAllText(path, list.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return Relative(root, path);
    }

    private static string CopyInto(string file, string directory, string root)
    {
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, Path.GetFileName(file));
        if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            File.Copy(file, target, overwrite: true);
        return Relative(root, target);
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static Dictionary<string, object?>? PodSpec(Dictionary<string, object?> doc) =>
        Kind(doc) == "CronJob" ? GetMap(doc, "spec", "jobTemplate", "spec", "template", "spec") : GetMap(doc, "spec", "template", "spec");

    private static IEnumerable<Dictionary<string, object?>> Containers(Dictionary<string, object?> pod) =>
        Sequence(pod, "containers").Concat(Sequence(pod, "initContainers")).OfType<Dictionary<string, object?>>();

    private static string Kind(Dictionary<string, object?> doc) => GetString(doc, "kind") ?? string.Empty;

    private static string Name(Dictionary<string, object?> doc) => GetString(doc, "metadata", "name") ?? string.Empty;

    private static IEnumerable<object?> Sequence(Dictionary<string, object?> map, string key) =>
        map.GetValueOrDefault(key) as List<object?> ?? Enumerable.Empty<object?>();

    private static Dictionary<string, object?>? GetMap(Dictionary<string, object?> map, params string[] path)
    {
        object? current = map;
        foreach (var key in path)
        {
            if (current is not Dictionary<string, object?> m || !m.TryGetValue(key, out current)) return null;
        }
        return current as Dictionary<string, object?>;
    }

    private static string? GetString(Dictionary<string, object?> map, params string[] path)
    {
        object? current = map;
        foreach (var key in path)
        {
            if (current is not Dictionary<string, object?> m || !m.TryGetValue(key, out current)) return null;
        }
        return current?.ToString();
    }

    private static int? GetInt(Dictionary<string, object?> map, string key) =>
        int.TryParse(map.GetValueOrDefault(key)?.ToString(), out var n) ? n : null;

    internal static IReadOnlyList<Dictionary<string, object?>> LoadDocuments(string path)
    {
        var deserializer = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();
        var result = new List<Dictionary<string, object?>>();
        foreach (var doc in Regex.Split(File.ReadAllText(path), @"^---\s*$", RegexOptions.Multiline))
        {
            if (string.IsNullOrWhiteSpace(doc)) continue;
            if (Normalize(deserializer.Deserialize<object?>(doc)) is Dictionary<string, object?> map) result.Add(map);
        }
        return result;
    }

    private static object? Normalize(object? value) => value switch
    {
        Dictionary<object, object?> map => map.ToDictionary(kv => kv.Key.ToString()!, kv => Normalize(kv.Value), StringComparer.Ordinal),
        List<object?> list => list.Select(Normalize).ToList(),
        _ => value
    };
}
