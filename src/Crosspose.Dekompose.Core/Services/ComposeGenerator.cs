using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Logging;
using Microsoft.Extensions.Logging;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Crosspose.Dekompose.Core.Services;

public sealed class ComposeGenerator
{
    private const string NatGatewayPlaceholder = "${NAT_GATEWAY_IP}";
    private const string WslHostPlaceholder = "${WSL_HOST_IP}";

    private readonly ILogger<ComposeGenerator> _logger;
    private Random _rand = new();
    private HashSet<int> _ownPorts = new();
    private readonly HashSet<int> _usedPorts = new();
    private readonly HashSet<int> _usedInfraPorts = new();
    private readonly HashSet<string> _windowsServiceNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _linuxServiceNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Secret, string Key), string> _secretKeyValues = new();
    private readonly HashSet<string> _secretFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Values the last conversion resolved for each secretKeyRef (secret name, key), before compose interpolation.</summary>
    public IReadOnlyDictionary<(string Secret, string Key), string> ResolvedSecretKeys => _secretKeyValues;

    /// <summary>Secrets the last conversion mounted as files; each is written under secrets/&lt;name&gt;/ in the output.</summary>
    public IReadOnlyCollection<string> ResolvedSecretFiles => _secretFiles;
    private readonly ISerializer _serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    private readonly Func<int, bool> _isPortAvailable;

    public ComposeGenerator(ILogger<ComposeGenerator> logger, Func<int, bool>? isPortAvailable = null)
    {
        _logger = logger;
        _isPortAvailable = isPortAvailable ?? CanBindPort;
    }

    // Binding also rejects Windows excluded ranges (Hyper-V/WinNAT) that netsh lists. Loopback only: a 0.0.0.0 listener
    // makes Windows Firewall prompt to allow the app; the active-listener list covers ports others hold on any address.
    private static bool CanBindPort(int port)
    {
        if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port))
            return false;
        try
        {
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    public async Task<ConversionSummary> GenerateAsync(
        string manifestPath,
        string outputDirectory,
        string networkName,
        bool includeInfra,
        bool remapServicePorts,
        IReadOnlyList<DekomposeRuleSet> ruleSets,
        CancellationToken cancellationToken)
    {
        var documents = LoadDocuments(manifestPath).ToList();
        if (!documents.Any())
        {
            _logger.LogWarning("No Kubernetes resources found in manifest {Path}", manifestPath);
            return new ConversionSummary(Array.Empty<string>(), Array.Empty<string>());
        }

        // Same chart + values => same host ports on every dekompose, so dev URLs survive a re-dekompose.
        _rand = new Random(StableSeed(documents));
        _ownPorts = PortsFromPreviousOutputs(outputDirectory);

        var servicePortMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var converted = new List<ConvertedRecord>();
        var unconverted = new List<UnconvertedRecord>();
        var byWorkload = new Dictionary<string, Dictionary<string, List<ComposeService>>>(StringComparer.OrdinalIgnoreCase);

        var configMaps = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in documents)
        {
            if (!string.Equals(GetString(doc, "kind"), "ConfigMap", StringComparison.OrdinalIgnoreCase)) continue;
            var cmName = GetString(doc, "metadata", "name");
            if (string.IsNullOrWhiteSpace(cmName)) continue;
            var data = GetMap(doc, "data");
            if (data is null) continue;
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in data)
                if (kv.Value is string val) entries[kv.Key] = val;
            configMaps[cmName] = entries;
        }

        var runtimeContext = RuleRuntimeContext.Build(ruleSets, _logger, GetNextInfraHostPort);

        // Pre-pass 1: classify each workload's OS, so shared infra can collapse before infra names are registered.
        // Pre-pass 2: register all Service ports (needed by later passes).
        // Pre-pass 3: register VirtualService host aliases (needs ports + OS already populated).
        foreach (var doc in documents)
        {
            var kind = GetString(doc, "kind");
            if (!string.Equals(kind, "Deployment", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(kind, "Job", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(kind, "Rollout", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(kind, "StatefulSet", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(kind, "DaemonSet", StringComparison.OrdinalIgnoreCase))
                continue;
            RegisterWorkloadOs(doc, runtimeContext);
        }

        var sharedWindowsInfra = runtimeContext.ApplySharedInfra(_windowsServiceNames.Count > 0 && _linuxServiceNames.Count > 0);

        // Register infra service names in the port map so RemapServiceUrls can
        // rewrite bare hostnames (e.g. "mssql") for cross-OS communication.
        foreach (var (name, port) in runtimeContext.GetInfraPortMap())
        {
            servicePortMap.TryAdd(name, port);
            if (sharedWindowsInfra.Contains(name))
                _windowsServiceNames.Add(name);
            else
                _linuxServiceNames.Add(name); // infra runs on Linux/Podman by default
        }

        foreach (var doc in documents)
        {
            if (string.Equals(GetString(doc, "kind"), "Service", StringComparison.OrdinalIgnoreCase))
                RegisterServicePorts(doc, servicePortMap);
        }
        foreach (var doc in documents)
        {
            if (string.Equals(GetString(doc, "kind"), "VirtualService", StringComparison.OrdinalIgnoreCase))
                RegisterVirtualServiceAliases(doc, servicePortMap);
        }

        foreach (var doc in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = GetString(doc, "kind");
            var name = GetString(doc, "metadata", "name") ?? "(unknown)";

            if (string.IsNullOrWhiteSpace(kind))
            {
                unconverted.Add(new UnconvertedRecord(name, "Unknown", "Missing kind"));
                continue;
            }

            switch (kind)
            {
                case "Service":
                case "VirtualService":
                    break; // already handled in pre-passes above

                case "ConfigMap":
                    break;

                case "Deployment":
                case "Job":
                case "Rollout":
                case "StatefulSet":
                case "DaemonSet":
                    var services = ConvertWorkload(doc, kind, servicePortMap, runtimeContext, remapServicePorts, includeInfra, outputDirectory, configMaps);
                    if (services.Count == 0)
                    {
                        unconverted.Add(new UnconvertedRecord(name, kind, "No containers found"));
                        break;
                    }

                    var syncWave = ReadSyncWave(doc);
                    foreach (var svc in services)
                    {
                        svc.Wave = syncWave;
                        if (!byWorkload.TryGetValue(svc.Workload, out var osMap))
                        {
                            osMap = new Dictionary<string, List<ComposeService>>(StringComparer.OrdinalIgnoreCase);
                            byWorkload[svc.Workload] = osMap;
                        }

                        if (!osMap.TryGetValue(svc.Os, out var list))
                        {
                            list = new List<ComposeService>();
                            osMap[svc.Os] = list;
                        }

                        list.Add(svc);
                        converted.Add(new ConvertedRecord(svc.Name, kind, svc.Workload, svc.Os, $"docker-compose.{svc.Workload}.{svc.Os}.yml", svc.Name, name, svc.Container));
                    }
                    break;

                default:
                    unconverted.Add(new UnconvertedRecord(name, kind, "Unsupported kind"));
                    break;
            }
        }

        Directory.CreateDirectory(outputDirectory);

        PinHostNamePorts(byWorkload.Values.SelectMany(os => os.Values.SelectMany(svcs => svcs)).ToList(), runtimeContext.HostNames, runtimeContext.HostNamePorts);
        RewriteSameOsUrls(byWorkload.Values.SelectMany(os => os.Values.SelectMany(svcs => svcs)).ToList(), runtimeContext.HostNames);
        AddSyncWaveDependencies(byWorkload.Values.SelectMany(os => os.Values.SelectMany(svcs => svcs)).ToList());
        AddRuleDependencies(byWorkload.Values.SelectMany(os => os.Values.SelectMany(svcs => svcs)).ToList(), runtimeContext.DependsOn);

        foreach (var workloadKvp in byWorkload)
        {
            var workload = workloadKvp.Key;
            foreach (var osKvp in workloadKvp.Value)
            {
                var os = osKvp.Key;
                var osIsWindows = string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);
                var extraHosts = BuildExtraHosts(runtimeContext, osIsWindows);
                if (extraHosts.Count > 0)
                {
                    foreach (var svc in osKvp.Value)
                    {
                        svc.ExtraHosts.AddRange(extraHosts);
                    }
                }
                var composePath = Path.Combine(outputDirectory, $"docker-compose.{workload}.{os}.yml");
                var yaml = BuildComposeYaml(osKvp.Value, networkName, osIsWindows, runtimeContext.InfraWithHealthcheck, runtimeContext.NetworkAliases, runtimeContext.RestartAfter);
                await File.WriteAllTextAsync(composePath, yaml, cancellationToken);
                _logger.LogInformation("Wrote {Path} with {Count} services", composePath, osKvp.Value.Count);
            }
        }
        if (includeInfra)
        {
            await runtimeContext.EmitInfraAsync(outputDirectory, networkName, _serializer, cancellationToken);
        }

        DevOverlayBuilder.Write(
            outputDirectory,
            byWorkload.SelectMany(w => w.Value.SelectMany(os => os.Value.Select(svc => new DevOverlayBuilder.ServiceLocation(svc.Name, w.Key, os.Key)))),
            ruleSets,
            _logger);

        var reportPath = Path.Combine(outputDirectory, "conversion-report.yaml");
        var report = new Dictionary<string, object?>
        {
            ["converted"] = converted,
            ["unconverted"] = unconverted
        };
        var infraSummary = runtimeContext.GetInfraSummaries();
        if (infraSummary.Count > 0)
        {
            report["infraResources"] = infraSummary;
        }

        var infraNames = runtimeContext.GetInfraPortMap().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasLinuxApps = _linuxServiceNames.Any(n => !infraNames.Contains(n));

        // Pinned Windows ports (host port = container port) are published on every host address; no reverse proxy may listen there.
        var pinnedWindowsPorts = byWorkload.Values.SelectMany(os => os.Values.SelectMany(svcs => svcs))
            .Where(s => _windowsServiceNames.Contains(s.Name))
            .SelectMany(s => s.Ports)
            .Select(p => p.Split(':'))
            .Where(p => p.Length == 2 && p[0] == p[1] && int.TryParse(p[0], out _))
            .Select(p => int.Parse(p[0]))
            .ToHashSet();

        // Register port proxy requirements for cross-OS app service ports.
        foreach (var (svcName, hostPort) in servicePortMap)
        {
            var composeSvc = byWorkload.Values
                .SelectMany(os => os.Values.SelectMany(svcs => svcs))
                .FirstOrDefault(s => s.Name.Equals(svcName, StringComparison.OrdinalIgnoreCase));
            if (composeSvc?.Ports.Count > 0)
            {
                foreach (var portSpec in composeSvc.Ports)
                {
                    var parts = portSpec.Split(':');
                    if (parts.Length != 2 ||
                        !int.TryParse(parts[0], out var hp) ||
                        !int.TryParse(parts[1], out var cp))
                        continue;

                    // Forward: Linux services need NAT gateway proxies (Windows → Linux), but only when a Windows service exists to call them
                    // Remapped URLs address the host port, and container ports collide (every app on 8080), so proxy the host port too.
                    if (_windowsServiceNames.Count > 0 && _linuxServiceNames.Contains(svcName))
                        runtimeContext.RegisterPortProxyPorts(new[] { portSpec, $"{hp}:{hp}" });

                    // Reverse: Windows services need WSL host proxies (Linux → Windows). A pinned port (host port = container port)
                    // is already published on every host address, the WSL one included, and a proxy on it would block that publish.
                    // Only when a Linux service exists to call them: each rule holds its listen port on the host.
                    if (hasLinuxApps && _windowsServiceNames.Contains(svcName) && hp != cp)
                    {
                        if (!pinnedWindowsPorts.Contains(cp)) runtimeContext.RegisterReversePortProxyPort(cp, hp);
                        runtimeContext.RegisterReversePortProxyPort(hp, hp);
                    }
                }
            }
        }

        var portProxyRequirements = runtimeContext.GetPortProxyPorts();
        if (portProxyRequirements.Count > 0)
        {
            report["portProxyRequirements"] = portProxyRequirements
                .OrderBy(kvp => kvp.Key)
                .Select(kvp => new { port = kvp.Key, connectPort = kvp.Value, network = networkName })
                .ToList();
        }

        var reversePortProxyRequirements = runtimeContext.GetReversePortProxyPorts();
        if (reversePortProxyRequirements.Count > 0)
        {
            report["reversePortProxyRequirements"] = reversePortProxyRequirements
                .OrderBy(kvp => kvp.Key)
                .Select(kvp => new { port = kvp.Key, connectPort = kvp.Value })
                .ToList();
        }

        await File.WriteAllTextAsync(reportPath, _serializer.Serialize(report), cancellationToken);

        return new ConversionSummary(
            _windowsServiceNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
            _linuxServiceNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
    }


        private static string DetectOs(Dictionary<string, object?> templateSpec, string workload, RuleRuntimeContext runtimeContext)
        {
            // 1. Explicit rule-set override wins (use when chart doesn't set correct nodeSelector)
            if (runtimeContext.IsWindowsWorkload(workload))
                return "windows";

            // 2. Standard nodeSelector key
            var nodeOs = GetString(templateSpec, "nodeSelector", "kubernetes.io/os");
            if (!string.IsNullOrWhiteSpace(nodeOs))
                return nodeOs.ToLowerInvariant();

            // 3. Deprecated beta label
            var betaOs = GetString(templateSpec, "nodeSelector", "beta.kubernetes.io/os");
            if (!string.IsNullOrWhiteSpace(betaOs))
                return betaOs.ToLowerInvariant();

            // 4. nodeAffinity required rules — look for kubernetes.io/os: windows
            if (IsWindowsFromNodeAffinity(templateSpec))
                return "windows";

            return "linux";
        }

        private static bool IsWindowsFromNodeAffinity(Dictionary<string, object?> templateSpec)
        {
            if (!templateSpec.TryGetValue("affinity", out var affinityObj) || affinityObj is not Dictionary<string, object?> affinity)
                return false;
            if (!affinity.TryGetValue("nodeAffinity", out var naObj) || naObj is not Dictionary<string, object?> nodeAffinity)
                return false;
            if (!nodeAffinity.TryGetValue("requiredDuringSchedulingIgnoredDuringExecution", out var reqObj) || reqObj is not Dictionary<string, object?> required)
                return false;
            if (!required.TryGetValue("nodeSelectorTerms", out var termsObj) || termsObj is not List<object?> terms)
                return false;

            foreach (var termObj in terms)
            {
                if (termObj is not Dictionary<string, object?> term) continue;
                if (!term.TryGetValue("matchExpressions", out var exprsObj) || exprsObj is not List<object?> exprs) continue;
                foreach (var exprObj in exprs)
                {
                    if (exprObj is not Dictionary<string, object?> expr) continue;
                    var key = GetString(expr, "key");
                    if (!string.Equals(key, "kubernetes.io/os", StringComparison.OrdinalIgnoreCase)) continue;
                    var op = GetString(expr, "operator");
                    if (!string.Equals(op, "In", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!expr.TryGetValue("values", out var valsObj) || valsObj is not List<object?> vals) continue;
                    if (vals.Any(v => string.Equals(v?.ToString(), "windows", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }

            return false;
        }

        private List<ComposeService> ConvertWorkload(
            Dictionary<string, object?> doc,
            string kind,
            Dictionary<string, int> servicePortMap,
            RuleRuntimeContext runtimeContext,
            bool remapServicePorts,
            bool includeInfra,
            string outputDirectory,
            Dictionary<string, Dictionary<string, string>> configMaps)
        {
            var list = new List<ComposeService>();
            var name = GetString(doc, "metadata", "name") ?? "workload";
        var workload = name.Split('-', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "jobs";

        var template = GetMap(doc, "spec", "template", "spec");
        if (template is null) return list;

        var os = DetectOs(template, workload, runtimeContext);
        var volumes = ExtractVolumeDefinitions(template);

        var isCrossposeWorkload = string.Equals(workload, "crosspose", StringComparison.OrdinalIgnoreCase);
        var serviceWorkloadKey = isCrossposeWorkload ? "jobs" : workload;

        var containers = GetSequence(template, "containers");
        if (containers is null) return list;

        var claimedHostPorts = new HashSet<int>();
        foreach (var item in containers)
        {
            if (item is not Dictionary<string, object?> container) continue;
            var containerName = GetString(container, "name") ?? name;
            var svcName = BuildServiceName(serviceWorkloadKey, containerName, isCrossposeWorkload);
            var image = GetString(container, "image") ?? "unknown";

            var ports = new List<string>();
            var portSeq = GetSequence(container, "ports");
            if (portSeq is not null)
            {
                foreach (var p in portSeq)
                {
                    if (p is not Dictionary<string, object?> portMap) continue;
                    var containerPort = GetInt(portMap, "containerPort");
                    if (containerPort.HasValue)
                    {
                        // Reuse the host port already reserved by RegisterServicePorts so that
                        // the compose port, the servicePortMap, and any VirtualService aliases all
                        // agree on the same host port for this service.
                        // Priority: existing svcName entry (K8s Service "web-api") →
                        //           workload-level entry (K8s Service "app") → allocate new.
                        int hostPort;
                        if (servicePortMap.TryGetValue(svcName, out var existingPort))
                            hostPort = existingPort;
                        else if (servicePortMap.TryGetValue(serviceWorkloadKey, out var workloadPort))
                            hostPort = workloadPort;
                        else
                            hostPort = GetNextHostPort();
                        // Sidecars in the same workload must not share the workload's reserved host port.
                        var isSidecarPort = !claimedHostPorts.Add(hostPort);
                        if (isSidecarPort)
                        {
                            hostPort = GetNextHostPort();
                            claimedHostPorts.Add(hostPort);
                        }
                        ports.Add($"{hostPort}:{containerPort.Value}");
                        servicePortMap[svcName] = hostPort;
                        // Keep the workload-level entry in sync so VirtualService aliases resolve correctly.
                        if (!isSidecarPort) servicePortMap[serviceWorkloadKey] = hostPort;
                    }
                }
            }

            var (env, infraDependencies) = BuildEnvironment(container, servicePortMap, runtimeContext, remapServicePorts, includeInfra, os);
            var service = new ComposeService
            {
                Name = svcName,
                Workload = serviceWorkloadKey,
                Container = containerName,
                Os = os,
                Image = image,
                Ports = ports,
                Environment = env,
                Restart = "on-failure",
                IsJob = string.Equals(kind, "Job", StringComparison.OrdinalIgnoreCase),
                Healthcheck = TranslateProbe(GetMap(container, "livenessProbe") ?? GetMap(container, "readinessProbe"), os, portSeq, GetMap(container, "startupProbe")),
                Resources = ResourcesFor(container, svcName, os)
            };
            var volumeMounts = BuildVolumes(container, volumes, runtimeContext, outputDirectory, os, configMaps, servicePortMap, remapServicePorts, service.NamedVolumeRefs, serviceWorkloadKey);
            service.Volumes.AddRange(volumeMounts);
            if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
                _windowsServiceNames.Add(service.Name);
            else
                _linuxServiceNames.Add(service.Name);
            foreach (var infra in infraDependencies)
                service.DependsOn.Add(infra);
            list.Add(service);
        }

        // Process initContainers — emit as run-once services that the main containers depend on.
        var initContainers = GetSequence(template, "initContainers");
        if (initContainers is not null)
        {
            foreach (var item in initContainers)
            {
                if (item is not Dictionary<string, object?> container) continue;
                var containerName = GetString(container, "name") ?? "init";
                var svcName = BuildServiceName(serviceWorkloadKey, containerName, false);
                var image = GetString(container, "image") ?? "unknown";

                // Extract command and args so the init container runs its intended entrypoint,
                // not the image's default CMD (e.g. the cp to populate the shared volume).
                var cmdSeq = GetSequence(container, "command");
                var argsSeq = GetSequence(container, "args");
                var command = cmdSeq?.OfType<string>().ToList();
                List<string>? args = null;
                if (argsSeq is not null)
                {
                    // K8s args may be a sequence of strings or a multi-line scalar joined into one element.
                    var rawArgs = argsSeq.OfType<string>().ToList();
                    args = rawArgs.Count > 0 ? rawArgs : null;
                }

                var initService = new ComposeService
                {
                    Name = svcName,
                    Workload = serviceWorkloadKey,
                    Os = os,
                    Image = image,
                    Restart = null, // omit restart key — "no" serialises to YAML bool false which podman rejects
                    IsJob = true,
                    IsInitContainer = true,
                    Command = command,
                    Args = args,
                    User = GetRunAsUserName(container),
                    Resources = ResourcesFor(container, svcName, os)
                };
                var volumeMounts = BuildVolumes(container, volumes, runtimeContext, outputDirectory, os, configMaps, servicePortMap, remapServicePorts, initService.NamedVolumeRefs, serviceWorkloadKey);
                initService.Volumes.AddRange(volumeMounts);
                if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
                    _windowsServiceNames.Add(initService.Name);
                else
                    _linuxServiceNames.Add(initService.Name);
                list.Add(initService);
            }
        }

        return list;
    }

        private (Dictionary<string, string> Environment, HashSet<string> InfraDependencies) BuildEnvironment(
            Dictionary<string, object?> container,
            Dictionary<string, int> servicePortMap,
            RuleRuntimeContext runtimeContext,
            bool remapServicePorts,
            bool includeInfra,
            string os)
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var infraDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var envSeq = GetSequence(container, "env");
            if (envSeq is null) return (env, infraDependencies);
            var serviceIsWindows = string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);

            foreach (var e in envSeq)
            {
                if (e is not Dictionary<string, object?> map) continue;
                var name = GetString(map, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;

                string? resolved = null;
                var literalValue = GetString(map, "value");
                if (!string.IsNullOrWhiteSpace(literalValue))
                {
                    if (includeInfra)
                    {
                        foreach (var infra in runtimeContext.GetReferencedInfraNames(literalValue!))
                        {
                            if (runtimeContext.IsInfraCompatible(infra, serviceIsWindows))
                            {
                                infraDependencies.Add(infra);
                            }
                        }
                    }
                    resolved = remapServicePorts
                        ? RemapServiceUrls(literalValue!, servicePortMap, runtimeContext, os, name)
                        : literalValue;
                    resolved = runtimeContext.Detokenize(resolved, os);
                }
                else if (map.TryGetValue("valueFrom", out var vfObj) && vfObj is Dictionary<string, object?> vfMap)
                {
                    var (resolvedFromSecret, secretInfra) = ResolveValueFrom(vfMap, runtimeContext, os);
                    resolved = resolvedFromSecret;
                    if (includeInfra)
                    {
                        foreach (var infra in secretInfra)
                        {
                            if (runtimeContext.IsInfraCompatible(infra, serviceIsWindows))
                            {
                                infraDependencies.Add(infra);
                            }
                        }
                    }
                }
                else if (map.ContainsKey("value"))
                {
                    resolved = literalValue ?? string.Empty;
                }

            if (resolved is not null)
            {
                env[name!] = runtimeContext.KeepsLoopback(name!) ? resolved : RewriteLoopbackHosts(resolved, os);
            }
        }

        return (env, infraDependencies);
    }

    private (string? Value, IReadOnlyCollection<string> InfraDependencies) ResolveValueFrom(Dictionary<string, object?> valueFrom, RuleRuntimeContext runtimeContext, string os)
    {
        if (valueFrom.TryGetValue("secretKeyRef", out var secretRefObj) && secretRefObj is Dictionary<string, object?> secretRef)
        {
            var secretName = GetString(secretRef, "name");
            var key = GetString(secretRef, "key");
            var resolved = runtimeContext.ResolveSecretValue(secretName, key, os);
            if (resolved.Value is not null && !string.IsNullOrWhiteSpace(secretName) && !string.IsNullOrWhiteSpace(key))
                _secretKeyValues[(secretName!, key!)] = resolved.Value;
            return resolved;
        }

        return (null, Array.Empty<string>());
    }

        private List<string> BuildVolumes(
            Dictionary<string, object?> container,
            Dictionary<string, Dictionary<string, object?>> volumes,
            RuleRuntimeContext runtimeContext,
            string outputDirectory,
            string os,
            Dictionary<string, Dictionary<string, string>> configMaps,
            Dictionary<string, int>? servicePortMap = null,
            bool remapServicePorts = false,
            HashSet<string>? namedVolumeRefs = null,
            string workload = "")
        {
        var mounts = new List<string>();
        var vmSeq = GetSequence(container, "volumeMounts");
        if (vmSeq is null || volumes.Count == 0) return mounts;

        foreach (var vm in vmSeq)
        {
            if (vm is not Dictionary<string, object?> mount) continue;
            var name = GetString(mount, "name");
            var mountPath = GetString(mount, "mountPath");
            var ro = GetBool(mount, "readOnly") ?? false;
            var subPath = GetString(mount, "subPath");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(mountPath)) continue;

            if (!volumes.TryGetValue(name!, out var volMap))
            {
                continue;
            }

            if (volMap.ContainsKey("configMap"))
            {
                var cm = GetMap(volMap, "configMap");
                var cmName = GetString(cm ?? new(), "name") ?? name!;
                var mode = ro ? "ro" : "rw";
                var hostPath = FormatHostPath(Path.Combine("configmaps", cmName), os);
                var containerPath = AdjustContainerPathForOs(mountPath!, os);
                EnsureHostPathExists(outputDirectory, hostPath);
                if (configMaps.TryGetValue(cmName, out var cmData))
                {
                    var trimmed = hostPath.TrimStart('.', '\\', '/').Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                    var absDir = Path.Combine(outputDirectory, trimmed);
                    foreach (var (key, rawValue) in cmData)
                    {
                        var value = remapServicePorts && servicePortMap is not null
                            ? RemapServiceUrls(rawValue, servicePortMap, runtimeContext, os)
                            : rawValue;
                        File.WriteAllText(Path.Combine(absDir, key), value);
                    }
                }
                if (!string.IsNullOrWhiteSpace(subPath))
                    hostPath = FormatHostPath(Path.Combine("configmaps", cmName, subPath!), os);
                mounts.Add($"{hostPath}:{containerPath}:{mode}");
                continue;
            }

            if (volMap.ContainsKey("secret"))
            {
                var secretMap = GetMap(volMap, "secret") ?? new Dictionary<string, object?>();
                var secretName = GetString(secretMap, "secretName") ?? GetString(volMap, "secretName");
                var materialized = runtimeContext.ResolveSecretFile(secretName, outputDirectory);
                if (materialized is null) continue;
                _secretFiles.Add(secretName!);

                var hostPath = string.IsNullOrWhiteSpace(subPath)
                    ? FormatHostPath(materialized.RelativeDirectory, os)
                    : FormatHostPath(materialized.RelativeDataFilePath ?? materialized.RelativeFilePath, os);
                var containerPath = string.IsNullOrWhiteSpace(subPath)
                    ? mountPath!
                    : BuildContainerPath(mountPath!, subPath);
                containerPath = AdjustContainerPathForOs(containerPath, os);
                var mode = ro ? "ro" : "rw";
                mounts.Add($"{hostPath}:{containerPath}:{mode}");
                continue;
            }

            if (volMap.ContainsKey("emptyDir"))
            {
                // emptyDir volumes are shared between init containers and the main container within
                // a Pod. In compose there's no equivalent — map to a named volume so init + main
                // services can share the data across containers.
                var namedVol = string.IsNullOrWhiteSpace(workload) ? name! : $"{workload}-{name}";
                var containerPath = AdjustContainerPathForOs(mountPath!, os);
                var mode = ro ? "ro" : "rw";
                mounts.Add($"{namedVol}:{containerPath}:{mode}");
                namedVolumeRefs?.Add(namedVol);
                continue;
            }
        }

        return mounts;
    }

    private static Dictionary<string, Dictionary<string, object?>> ExtractVolumeDefinitions(Dictionary<string, object?> template)
    {
        var result = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        var volumeSeq = GetSequence(template, "volumes");
        if (volumeSeq is null) return result;

        foreach (var volume in volumeSeq)
        {
            if (volume is not Dictionary<string, object?> volMap) continue;
            var name = GetString(volMap, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            result[name!] = volMap;
        }

        return result;
    }

    private static string BuildContainerPath(string mountPath, string? subPath)
    {
        if (string.IsNullOrWhiteSpace(subPath)) return mountPath;
        if (mountPath.EndsWith("/") || mountPath.EndsWith("\\")) return mountPath + subPath;
        var separator = mountPath.Contains('\\') ? "\\" : "/";
        return $"{mountPath}{separator}{subPath}";
    }

    private static string FormatHostPath(string relativePath, string os)
    {
        var trimmed = relativePath.TrimStart('.', '\\', '/');
        if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
        {
            var windowsPath = trimmed.Replace('/', '\\');
            return $".\\{windowsPath}";
        }

        var posixPath = trimmed.Replace('\\', '/');
        return $"./{posixPath}";
    }

    private static void EnsureHostPathExists(string outputDirectory, string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath)) return;

        if (Path.IsPathRooted(hostPath))
        {
            Directory.CreateDirectory(hostPath);
            return;
        }

        var trimmed = hostPath.TrimStart('.', '\\', '/');
        if (string.IsNullOrWhiteSpace(trimmed)) return;

        var normalized = trimmed.Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        var absolute = Path.Combine(outputDirectory, normalized);
        Directory.CreateDirectory(absolute);
    }

    private static string AdjustContainerPathForOs(string containerPath, string os)
    {
        if (!string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
        {
            return containerPath;
        }

        if (string.IsNullOrWhiteSpace(containerPath)) return containerPath;
        if (containerPath.Contains(':')) return containerPath;
        var normalized = containerPath.Replace('\\', '/');
        if (!normalized.StartsWith("/"))
        {
            normalized = "/" + normalized;
        }
        return $"C:{normalized}";
    }

    private static string BuildSecretRelativeDirectory(string secretName)
    {
        var safe = SanitizeSegment(secretName, "secret");
        return Path.Combine("secrets", safe);
    }

    private static string SanitizeSegment(string? value, string fallback)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value;
        var invalid = Path.GetInvalidFileNameChars();
        var buffer = candidate.Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray();
        return new string(buffer);
    }

    /// <summary>
    /// Pre-pass: determines whether a workload runs on Windows or Linux and records every
    /// service name it would produce into <see cref="_windowsServiceNames"/> or
    /// <see cref="_linuxServiceNames"/>. Must run before any <c>RemapServiceUrls</c> call
    /// so cross-OS URL rewrites use the correct host.
    /// </summary>
    private void RegisterWorkloadOs(Dictionary<string, object?> doc, RuleRuntimeContext runtimeContext)
    {
        var name = GetString(doc, "metadata", "name") ?? "workload";
        var workload = name.Split('-', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "jobs";
        var template = GetMap(doc, "spec", "template", "spec");
        if (template is null) return;

        var os = DetectOs(template, workload, runtimeContext);
        var isCrossposeWorkload = string.Equals(workload, "crosspose", StringComparison.OrdinalIgnoreCase);
        var serviceWorkloadKey = isCrossposeWorkload ? "jobs" : workload;

        foreach (var seqKey in new[] { "containers", "initContainers" })
        {
            var containers = GetSequence(template, seqKey);
            if (containers is null) continue;
            foreach (var item in containers)
            {
                if (item is not Dictionary<string, object?> container) continue;
                var containerName = GetString(container, "name") ?? name;
                var svcName = BuildServiceName(serviceWorkloadKey, containerName, isCrossposeWorkload);
                if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
                    _windowsServiceNames.Add(svcName);
                else
                    _linuxServiceNames.Add(svcName);
            }
        }
    }

    private void RegisterServicePorts(Dictionary<string, object?> doc, Dictionary<string, int> servicePortMap)
    {
        var name = GetString(doc, "metadata", "name");
        if (string.IsNullOrWhiteSpace(name)) return;

        var ports = GetSequence(doc, "spec", "ports");
        if (ports is null) return;

        foreach (var p in ports)
        {
            if (p is not Dictionary<string, object?> portMap) continue;
            var port = GetInt(portMap, "port");
            if (!port.HasValue) continue;

            var host = GetNextHostPort();
            servicePortMap[name!] = host;
        }
    }

    /// <summary>
    /// Reads a VirtualService and registers each host as an alias pointing to the same
    /// host port as the destination k8s service. This lets RemapServiceUrls resolve URLs
    /// like https://local-dev-svc-billing.example.com to localhost:&lt;port&gt; even though
    /// the service port map key is "web-api", not "billing".
    /// </summary>
    private void RegisterVirtualServiceAliases(Dictionary<string, object?> doc, Dictionary<string, int> servicePortMap)
    {
        var hosts = GetSequence(doc, "spec", "hosts");
        if (hosts is null) return;

        // Get the destination service name from the first http route
        var http = GetSequence(doc, "spec", "http");
        if (http is null) return;
        string? destService = null;
        foreach (var route in http)
        {
            if (route is not Dictionary<string, object?> routeMap) continue;
            var routeSeq = GetSequence(routeMap, "route");
            if (routeSeq is null) continue;
            foreach (var r in routeSeq)
            {
                if (r is not Dictionary<string, object?> rm) continue;
                destService = GetString(GetMap(rm, "destination") ?? [], "host");
                if (!string.IsNullOrWhiteSpace(destService)) break;
            }
            if (!string.IsNullOrWhiteSpace(destService)) break;
        }

        if (string.IsNullOrWhiteSpace(destService)) return;
        if (!servicePortMap.TryGetValue(destService!, out var port)) return;

        // Determine OS of the destination service so aliases inherit the same OS classification.
        var destIsWindows = _windowsServiceNames.Contains(destService!);

        // Register each VirtualService host as an alias for the destination port.
        // Extract just the subdomain prefix (before the first dot) as the alias key
        // so RemapServiceUrls can match it via the svc-<name> extraction.
        foreach (var hostObj in hosts)
        {
            var host = hostObj as string ?? hostObj?.ToString();
            if (string.IsNullOrWhiteSpace(host)) continue;
            var subdomain = host!.Split('.')[0]; // e.g. "local-dev-svc-billing"
            // Extract the svc-<name> portion that RemapServiceUrls captures
            var svcIdx = subdomain.IndexOf("svc-", StringComparison.OrdinalIgnoreCase);
            if (svcIdx >= 0)
            {
                var svcName = subdomain[(svcIdx + 4)..]; // e.g. "billing"
                if (!string.IsNullOrWhiteSpace(svcName) && !servicePortMap.ContainsKey(svcName))
                {
                    servicePortMap[svcName] = port;
                    // Propagate OS so HostFor() resolves cross-OS aliases correctly.
                    if (destIsWindows) _windowsServiceNames.Add(svcName);
                    else _linuxServiceNames.Add(svcName);
                }
            }
        }
    }

    private string BuildComposeYaml(List<ComposeService> services, string networkName, bool isWindows, HashSet<string>? infraWithHealthcheck = null, IReadOnlyDictionary<string, List<string>>? networkAliases = null, IReadOnlyDictionary<string, List<string>>? restartAfter = null)
    {
        var jobs = services
            .Where(s => s.IsJob && !s.IsInitContainer)
            .ToList();

        var initContainerNames = services
            .Where(s => s.IsInitContainer)
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var svcMap = new Dictionary<string, object?>();
        foreach (var svc in services)
        {
            var definition = new Dictionary<string, object?>
            {
                ["image"] = svc.Image,
                ["networks"] = ServiceNetworks(networkName, svc.Name, networkAliases)
            };
            if (!string.IsNullOrWhiteSpace(svc.Restart))
            {
                definition["restart"] = svc.Restart;
            }
            // Lets Doctor tell a finished or failed one-shot job from a service stuck restarting.
            if (svc.IsJob)
            {
                definition["labels"] = new Dictionary<string, object?> { ["crosspose.job"] = "true" };
            }
            if (restartAfter is not null && restartAfter.TryGetValue(svc.Name, out var after) && after.Count > 0)
            {
                definition["x-crosspose-restart-after"] = after;
            }

            // K8s command → compose entrypoint; K8s args → compose command.
            if (svc.Command is { Count: > 0 })
                definition["entrypoint"] = svc.Command;
            if (svc.Args is { Count: > 0 })
                definition["command"] = svc.Args;
            if (!string.IsNullOrWhiteSpace(svc.User))
                definition["user"] = svc.User;

            if (svc.Ports.Any())
            {
                definition["ports"] = svc.Ports;
            }

            if (svc.Environment.Any())
            {
                definition["environment"] = QuotedEnvironment.From(svc.Environment);
            }

            var depMap = new Dictionary<string, object?>();
            // Non-job services depend on job services (schema migrations etc.) in the same file.
            // podman-compose 1.x ignores the condition; the Crosspose orchestrator's start gate enforces it for Linux files.
            // A job in a later Argo CD sync wave runs after this service instead (see AddSyncWaveDependencies).
            if (!svc.IsJob)
            {
                foreach (var job in jobs.Where(j => j.Wave <= svc.Wave))
                    depMap[job.Name] = new Dictionary<string, object?> { ["condition"] = "service_completed_successfully" };
            }
            foreach (var (dep, condition) in svc.WaveDependsOn.Where(d => !depMap.ContainsKey(d.Key)))
                depMap[dep] = new Dictionary<string, object?> { ["condition"] = condition };
            // All services (including other jobs) wait for init containers to finish populating shared volumes.
            if (!svc.IsInitContainer)
            {
                foreach (var init in initContainerNames.Where(n => !depMap.ContainsKey(n)))
                    depMap[init] = new Dictionary<string, object?> { ["condition"] = "service_completed_successfully" };
            }
            // Infra dependencies use service_healthy when the infra service declares a healthcheck,
            // otherwise service_started. This relies on the healthcheck being correctly configured
            // (e.g. mssql uses /opt/mssql-tools18/bin/sqlcmd so the check actually passes).
            foreach (var dep in svc.DependsOn.Where(d => !depMap.ContainsKey(d)))
            {
                var condition = infraWithHealthcheck?.Contains(dep) == true ? "service_healthy" : "service_started";
                depMap[dep] = new Dictionary<string, object?> { ["condition"] = condition };
            }
            if (depMap.Count > 0)
            {
                definition["depends_on"] = depMap;
            }

            var volumes = new List<string>(svc.Volumes);

            if (volumes.Any())
            {
                definition["volumes"] = volumes;
            }

            if (svc.Healthcheck is not null && svc.Healthcheck.Count > 0)
            {
                definition["healthcheck"] = svc.Healthcheck;
            }

            if (svc.ExtraHosts.Any())
            {
                definition["extra_hosts"] = svc.ExtraHosts;
            }

            foreach (var (key, value) in svc.Resources)
                definition[key] = value;

            svcMap[svc.Name] = definition;
        }

        // Windows containers run on the host HNS NAT stack. Creating additional NAT
        // networks alongside the default "nat" fails with HNS 0x32 ("not supported").
        // Reference the existing "nat" network as external so no new network is created.
        object? networkDefinition = isWindows
            ? new Dictionary<string, object?> { ["external"] = true, ["name"] = "nat" }
            : (object?)new { };

        // Collect named volumes (from emptyDir) declared across all services.
        var allNamedVolumes = services
            .SelectMany(s => s.NamedVolumeRefs)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allNamedVolumes.Count > 0)
        {
            var namedVolumesMap = allNamedVolumes.ToDictionary(v => v, _ => (object?)null);
            var compose = new
            {
                services = svcMap,
                networks = new Dictionary<string, object?> { { networkName, networkDefinition } },
                volumes = namedVolumesMap
            };
            return _serializer.Serialize(compose);
        }

        var composeNoVolumes = new
        {
            services = svcMap,
            networks = new Dictionary<string, object?> { { networkName, networkDefinition } }
        };

        return _serializer.Serialize(composeNoVolumes);
    }

    private static string BuildServiceName(string workload, string containerName, bool skipWorkloadPrefix = false)
    {
        if (string.IsNullOrWhiteSpace(workload)) return containerName;
        var prefix = workload + "-";
        if (skipWorkloadPrefix)
        {
            const string crossposePrefix = "crosspose-";
            if (containerName.StartsWith(crossposePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return containerName[crossposePrefix.Length..];
            }
            return containerName;
        }

        if (containerName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return containerName;
        }

        return $"{workload}-{containerName}";
    }

        private string RewriteLoopbackHosts(string value, string os)
        {
        if (string.IsNullOrWhiteSpace(value)) return value;
        if (!string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase)) return value;

        var result = ReplaceHostAlias(value, "host.docker.internal");
        result = ReplaceHostAlias(result, "localhost");
        result = ReplaceHostAlias(result, "127.0.0.1");
        return result;
        }

        private string ReplaceHostAlias(string value, string alias)
        {
            var pattern = $"(?<![A-Za-z0-9._-]){Regex.Escape(alias)}(?![A-Za-z0-9._-])";
            return Regex.Replace(value, pattern, NatGatewayPlaceholder, RegexOptions.IgnoreCase);
        }

    private string RemapServiceUrls(string value, Dictionary<string, int> servicePortMap, RuleRuntimeContext runtimeContext, string callerOs = "linux", string? envName = null)
    {
        var callerIsLinux = !string.Equals(callerOs, "windows", StringComparison.OrdinalIgnoreCase);

        // Choose host based on whether the target service is on a different OS from the caller.
        // Windows caller → Linux target: use NAT_GATEWAY_IP (Docker nat gateway → WSL via portproxy).
        // Linux caller → Windows target: use WSL_HOST_IP (WSL host adapter → Docker via reverse portproxy).
        // Same-OS: localhost is correct (same compose network).
        string HostFor(string svc)
        {
            if (_windowsServiceNames.Contains(svc) && callerIsLinux)
                return WslHostPlaceholder;
            if (_linuxServiceNames.Contains(svc) && !callerIsLinux)
                return runtimeContext.GetInfraNamesForOs(true).Contains(svc, StringComparer.OrdinalIgnoreCase) ? "localhost" : NatGatewayPlaceholder;
            return "localhost";
        }

        // Rewrite in-cluster Kubernetes service URLs: <svc>.default.svc.cluster.local → localhost:<port>
        // These URLs are cluster-internal and never reachable outside k8s — blank them if not running locally.
        var clusterRegex = new Regex("(?:https?://)?(?<svc>[A-Za-z0-9-]+)\\.default\\.svc\\.cluster\\.local(?::(?<port>\\d+))?(?<path>/[^\\s\"']*)?", RegexOptions.IgnoreCase);
        value = clusterRegex.Replace(value, m =>
        {
            var svc = m.Groups["svc"].Value;
            if (servicePortMap.TryGetValue(svc, out var hostPort))
                return $"http://{HostFor(svc)}:{hostPort}{m.Groups["path"].Value}";
            return "http://not-deployed";
        });

        // Rewrite external service root URLs matching configured glob patterns (local-service-match).
        // Glob supports a single * in the subdomain: e.g. "local-*.example.com".
        // The * portion must contain "svc-<name>" from which the service name is extracted.
        // If found in the local port map → http://localhost:<port>. If not (disabled in values) → blank.
        foreach (var pattern in runtimeContext.LocalServicePatterns)
        {
            var svcRegex = BuildServiceGlobRegex(pattern);
            if (svcRegex is null) continue;
            value = svcRegex.Replace(value, m =>
            {
                var svc = m.Groups["svc"].Value;
                if (servicePortMap.TryGetValue(svc, out var hostPort))
                {
                    var path = m.Groups["path"].Value;
                    return $"http://{HostFor(svc)}:{hostPort}{path}";
                }
                return "http://not-deployed";
            });
        }

        // Rewrite bare service-name references that point to a service on a different OS.
        // Same-OS services stay as compose service names (they resolve via Docker/Podman DNS).
        // Cross-OS services get rewritten to NAT_GATEWAY_IP.
        foreach (var (svcName, hostPort) in servicePortMap)
        {
            var host = HostFor(svcName);
            // Skip same-OS — the compose service name is the correct hostname.
            if (host == "localhost") continue;

            if (value.Equals(svcName, StringComparison.OrdinalIgnoreCase))
            {
                value = host;
            }
            else
            {
                var barePattern = $@"(?<![A-Za-z0-9._-]){Regex.Escape(svcName)}(?![A-Za-z0-9._-])";
                value = Regex.Replace(value, barePattern, host, RegexOptions.IgnoreCase);
            }
        }

        // Apply explicit url-overrides from config (case-insensitive substring replace).
        foreach (var (from, to, envNames) in runtimeContext.UrlOverrides)
        {
            if (envNames.Count > 0 && (envName is null || !envNames.Contains(envName)))
                continue;
            var idx = value.IndexOf(from, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
                value = value[..idx] + to + value[(idx + from.Length)..];
        }

        return value;
    }

    /// <summary>
    /// Converts a glob hostname pattern (e.g. <c>local-*.example.com</c>) into a regex
    /// that matches the full service URL and captures the service name from the <c>svc-&lt;name&gt;</c>
    /// segment within the wildcard portion.
    /// </summary>
    internal static Regex? BuildServiceGlobRegex(string pattern)
    {
        var star = pattern.IndexOf('*');
        if (star < 0)
        {
            // No wildcard — treat the whole string as a domain suffix.
            var escaped = Regex.Escape(pattern.TrimStart('.'));
            return new Regex(
                $@"https?://(?:[A-Za-z0-9-]+-)?svc-(?<svc>[A-Za-z0-9-]+)\.{escaped}(?<path>/[^\s""']*)?",
                RegexOptions.IgnoreCase);
        }

        // Split around the single *.
        var prefix = Regex.Escape(pattern[..star]);
        var suffix = Regex.Escape(pattern[(star + 1)..]);
        // The * matches the environment prefix + "svc-<name>", e.g. "dev-svc-core".
        return new Regex(
            $@"https?://{prefix}(?:[A-Za-z0-9-]+-)?svc-(?<svc>[A-Za-z0-9-]+){suffix}(?<path>/[^\s""']*)?",
            RegexOptions.IgnoreCase);
    }

    // A port our own earlier output of this chart uses is free for us: the running stack holds it.
    private bool PortFree(int port) => _ownPorts.Contains(port) || _isPortAvailable(port);

    private HashSet<int> PortsFromPreviousOutputs(string outputDirectory)
    {
        var ports = new HashSet<int>();
        var full = Path.GetFullPath(outputDirectory);
        var parent = Path.GetDirectoryName(full);
        if (parent is null) return ports;
        var pattern = "^" + Regex.Escape(Regex.Replace(Path.GetFileName(full), @"-\d+$", string.Empty)) + @"(-\d+)?$";
        bool Ours(string name) => Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase);
        void Scan(string yaml)
        {
            foreach (Match m in Regex.Matches(yaml, @"^\s*-\s*""?(\d+):\d+", RegexOptions.Multiline))
                ports.Add(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        }

        try
        {
            // --compress removes the output folders, so read earlier zips and deployed copies as well.
            var roots = new List<string> { parent, CrossposeEnvironment.DeploymentDirectory };
            foreach (var root in roots.Where(Directory.Exists))
            {
                foreach (var dir in Directory.GetDirectories(root).Where(d => Ours(Path.GetFileName(d))))
                    foreach (var file in Directory.GetFiles(dir, "docker-compose.*.yml", SearchOption.AllDirectories))
                        Scan(File.ReadAllText(file));
            }
            if (Directory.Exists(parent))
            {
                foreach (var zipPath in Directory.GetFiles(parent, "*.zip").Where(z => Ours(Path.GetFileNameWithoutExtension(z))))
                {
                    using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
                    foreach (var entry in zip.Entries.Where(e => Regex.IsMatch(e.Name, @"^docker-compose\..*\.yml$")))
                    {
                        using var reader = new StreamReader(entry.Open());
                        Scan(reader.ReadToEnd());
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning("event=dekompose.ports.previous_read_failed output={Output} error={Error}", outputDirectory, ex.Message);
        }
        return ports;
    }

    private static int StableSeed(IEnumerable<Dictionary<string, object?>> documents)
    {
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var doc in documents)
            {
                var kind = doc.TryGetValue("kind", out var k) ? k?.ToString() : null;
                var name = doc.TryGetValue("metadata", out var m) && m is Dictionary<string, object?> meta && meta.TryGetValue("name", out var n) ? n?.ToString() : null;
                foreach (var ch in $"{kind}/{name}|")
                {
                    hash = (hash ^ ch) * 16777619;
                }
            }
            return hash;
        }
    }

    private int GetNextHostPort()
    {
        // Must stay below Windows dynamic port range (starts at 49152 by default).
        // Using 30000-39999 to avoid overlap with infra ports (40000-49999).
        const int min = 30000;
        const int max = 39999;
        int port;
        do
        {
            port = _rand.Next(min, max);
        } while (!PortFree(port) || !_usedPorts.Add(port));
        return port;
    }

    private int GetNextInfraHostPort()
    {
        const int min = 40000;
        const int max = 50000;
        int port;
        do
        {
            port = _rand.Next(min, max);
        } while (!PortFree(port) || !_usedInfraPorts.Add(port) || _usedPorts.Contains(port));
        return port;
    }

    private IEnumerable<Dictionary<string, object?>> LoadDocuments(string path)
    {
        var deserializer = new DeserializerBuilder()
            .IgnoreUnmatchedProperties()
            .Build();

        var content = File.ReadAllText(path);
        var docs = Regex.Split(content, @"^---\s*$", RegexOptions.Multiline);

        foreach (var doc in docs)
        {
            if (string.IsNullOrWhiteSpace(doc)) continue;
            Dictionary<string, object?>? normalized = null;
            try
            {
                var raw = deserializer.Deserialize<Dictionary<object, object?>>(doc);
                normalized = Normalize(raw) as Dictionary<string, object?>;
            }
            catch (YamlException ex)
            {
                _logger.LogWarning(ex, "Skipping YAML document in {Path}", path);
            }

            if (normalized is not null)
            {
                yield return normalized;
            }
        }
    }

    private static object? Normalize(object? value)
    {
        // YamlDotNet deserializes nested mappings as Dictionary<object, object> (non-nullable),
        // while the top-level type is Dictionary<object, object?> (nullable). Due to generic
        // invariance, IDictionary<object, object?> only matches the top-level. We must also
        // handle IDictionary<object, object> for nested maps, otherwise keys like
        // "kubernetes.io/os" inside nodeSelector are never converted to Dictionary<string, object?>
        // and GetNode silently fails to find them.
        if (value is IDictionary<object, object?> mapNullable)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in mapNullable)
                dict[kvp.Key?.ToString() ?? string.Empty] = Normalize(kvp.Value);
            return dict;
        }
        if (value is IDictionary<object, object> mapNonNullable)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in mapNonNullable)
                dict[kvp.Key?.ToString() ?? string.Empty] = Normalize(kvp.Value);
            return dict;
        }
        if (value is IEnumerable<object?> seqNullable && value is not string)
            return seqNullable.Select(Normalize).ToList();
        if (value is IEnumerable<object> seqNonNullable && value is not string)
            return seqNonNullable.Select(x => Normalize(x)).ToList();
        return value;
    }

    private static object? ConvertNode(YamlNode node)
    {
        switch (node)
        {
            case YamlScalarNode scalar:
                return scalar.Value;
            case YamlMappingNode map:
                var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in map.Children)
                {
                    if (entry.Key is YamlScalarNode key)
                    {
                        dict[key.Value ?? string.Empty] = ConvertNode(entry.Value);
                    }
                }
                return dict;
            case YamlSequenceNode seq:
                return seq.Children.Select(ConvertNode).ToList();
            default:
                return null;
        }
    }

    /// <summary>
    /// Translates a Kubernetes liveness or readiness probe into a Docker Compose healthcheck block.
    /// Returns null if the probe type is not supported or the probe map is missing.
    /// Supported: exec, httpGet (Linux: bash /dev/tcp, Windows: Invoke-WebRequest), tcpSocket (Linux only).
    /// </summary>
    private static Dictionary<string, object?>? TranslateProbe(Dictionary<string, object?>? probe, string os, List<object?>? containerPorts = null, Dictionary<string, object?>? startupProbe = null)
    {
        if (probe is null) return null;
        var isWindows = string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);

        List<object?>? test = null;

        var exec = GetMap(probe, "exec");
        if (exec is not null)
        {
            var cmd = GetSequence(exec, "command");
            if (cmd is not null && cmd.Count > 0)
            {
                var args = new List<object?> { "CMD" };
                args.AddRange(cmd);
                test = args;
            }
        }

        if (test is null)
        {
            var httpGet = GetMap(probe, "httpGet");
            if (httpGet is not null)
            {
                var path = GetString(httpGet, "path") ?? "/";
                var portStr = ResolveProbePort(GetInt(httpGet, "port")?.ToString() ?? GetString(httpGet, "port") ?? "80", containerPorts);
                var url = $"http://localhost:{portStr}{path}";
                test = isWindows
                    ? new List<object?> { "CMD", "powershell", "-command",
                        $"try {{ Invoke-WebRequest -UseBasicParsing -Uri '{url}' -TimeoutSec 5 | Out-Null }} catch {{ exit 1 }}" }
                    // The probe path matters (/live vs /ready). wget/curl first, then bash /dev/tcp for images that ship neither (Debian-based .NET images); Alpine and distroless images with no bash cannot be probed.
                    : new List<object?> { "CMD-SHELL", $"wget -qO- {url} || curl -sf {url} || bash -c 'exec 3<>/dev/tcp/localhost/{portStr} && printf \"GET {path} HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n\" >&3 && head -n1 <&3 | grep -q \" 2[0-9][0-9] \"' || exit 1" };
            }
        }

        if (test is null)
        {
            var tcpSocket = GetMap(probe, "tcpSocket");
            if (tcpSocket is not null && !isWindows)
            {
                var portStr = ResolveProbePort(GetInt(tcpSocket, "port")?.ToString() ?? GetString(tcpSocket, "port") ?? "80", containerPorts);
                test = new List<object?> { "CMD-SHELL", $"nc -z localhost {portStr}" };
            }
        }

        if (test is null) return null;

        var healthcheck = new Dictionary<string, object?> { ["test"] = test };

        var interval = GetInt(probe, "periodSeconds");
        if (interval.HasValue) healthcheck["interval"] = $"{interval.Value}s";

        var timeout = GetInt(probe, "timeoutSeconds");
        if (timeout.HasValue) healthcheck["timeout"] = $"{timeout.Value}s";

        // Kubernetes holds liveness off until the startupProbe passes (up to initialDelay + failureThreshold x period); compose's start_period is that grace.
        var startPeriod = GetInt(probe, "initialDelaySeconds");
        if (startupProbe is not null)
        {
            var budget = (GetInt(startupProbe, "initialDelaySeconds") ?? 0) + (GetInt(startupProbe, "failureThreshold") ?? 3) * (GetInt(startupProbe, "periodSeconds") ?? 10);
            startPeriod = Math.Max(startPeriod ?? 0, budget);
        }
        if (startPeriod.HasValue) healthcheck["start_period"] = $"{startPeriod.Value}s";

        var retries = GetInt(probe, "failureThreshold");
        if (retries.HasValue) healthcheck["retries"] = retries.Value;

        return healthcheck;
    }

    /// <summary>A probe may name a container port (for example "http"); a compose healthcheck needs the number.</summary>
    private static string ResolveProbePort(string port, List<object?>? containerPorts)
    {
        if (containerPorts is null || int.TryParse(port, out _)) return port;
        foreach (var item in containerPorts)
        {
            if (item is Dictionary<string, object?> p &&
                string.Equals(GetString(p, "name"), port, StringComparison.OrdinalIgnoreCase) &&
                GetInt(p, "containerPort") is { } number)
                return number.ToString();
        }
        return port;
    }

    private static Dictionary<string, object?>? GetMap(Dictionary<string, object?> map, params string[] path)
    {
        object? current = map;
        foreach (var segment in path)
        {
            if (current is Dictionary<string, object?> m && m.TryGetValue(segment, out var next))
            {
                current = next;
            }
            else
            {
                return null;
            }
        }
        return current as Dictionary<string, object?>;
    }

    private static string? GetRunAsUserName(Dictionary<string, object?> container)
    {
        var name = GetString(GetMap(container, "securityContext", "windowsOptions") ?? [], "runAsUserName");
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }


    private static List<object?>? GetSequence(Dictionary<string, object?> map, params string[] path)
    {
        var node = GetNode(map, path);
        return node as List<object?>;
    }

    private static object? GetNode(Dictionary<string, object?> map, params string[] path)
    {
        object? current = map;
        foreach (var segment in path)
        {
            if (current is Dictionary<string, object?> m && m.TryGetValue(segment, out var next))
            {
                current = next;
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private static string? GetString(Dictionary<string, object?> map, params string[] path)
    {
        var node = GetNode(map, path);
        return node as string;
    }

    private static int? GetInt(Dictionary<string, object?> map, params string[] path)
    {
        var node = GetNode(map, path);
        if (node is int i) return i;
        if (node is long l) return (int)l;
        if (node is string s && int.TryParse(s, out var parsed)) return parsed;
        return null;
    }

    private static bool? GetBool(Dictionary<string, object?> map, params string[] path)
    {
        var node = GetNode(map, path);
        if (node is bool b) return b;
        if (node is string s && bool.TryParse(s, out var parsed)) return parsed;
        return null;
    }

    private sealed record ConvertedRecord(string Name, string Kind, string Workload, string Os, string ComposeFile, string ServiceName, string Resource = "", string Container = "");
    private sealed record UnconvertedRecord(string Name, string Kind, string Reason);

    /// <summary>
    /// A container cannot reach another container of the same OS through localhost or the NAT gateway and a
    /// published host port (on Windows the request hairpins and hangs; on Linux localhost is the container itself);
    /// on the shared compose network it must use the target's service name and container port. Rewrites those URLs
    /// between services of the same OS.
    /// </summary>
    /// <summary>
    /// A service with a host name is published on its container port numbers, so one URL (name and container port) works
    /// from containers and from a browser on the host. Moves the service's allocated host ports there and repoints every
    /// URL that addressed the allocated port.
    /// </summary>
    private void PinHostNamePorts(IReadOnlyList<ComposeService> all, IReadOnlyDictionary<string, string> hostNames, IReadOnlyDictionary<string, int> hostNamePorts)
    {
        if (hostNames.Count == 0) return;
        var moved = new Dictionary<string, string>();
        foreach (var svc in all.Where(s => hostNames.ContainsKey(s.Name)))
        {
            // A host name with its own port publishes only that container port, on the same host port.
            if (hostNamePorts.TryGetValue(svc.Name, out var own))
            {
                if (!PortFree(own))
                    _logger.LogWarning("event=dekompose.host_name.port_in_use service={Service} port={Port} host port is in use on this machine; the stack will not start until it is freed",
                        svc.Name, own);
                svc.Ports.RemoveAll(p => p.Split(':') is { Length: 2 } parts && parts[1] == own.ToString());
                svc.Ports.Add($"{own}:{own}");
                continue;
            }
            for (var i = 0; i < svc.Ports.Count; i++)
            {
                var parts = svc.Ports[i].Split(':');
                if (parts.Length != 2 || parts[0] == parts[1] || !int.TryParse(parts[1], out var containerPort)) continue;
                if (!PortFree(containerPort))
                    _logger.LogWarning("event=dekompose.host_name.port_in_use service={Service} port={Port} host port is in use on this machine; the stack will not start until it is freed",
                        svc.Name, containerPort);
                moved[parts[0]] = parts[1];
                svc.Ports[i] = $"{parts[1]}:{parts[1]}";
            }
        }

        if (moved.Count == 0) return;
        var url = new Regex(@"(?<prefix>https?://(?:localhost|\$\{NAT_GATEWAY_IP\}|\$\{WSL_HOST_IP\}):)(?<port>\d+)", RegexOptions.IgnoreCase);
        foreach (var svc in all)
            foreach (var key in svc.Environment.Keys.ToList())
                svc.Environment[key] = url.Replace(svc.Environment[key], m =>
                    moved.TryGetValue(m.Groups["port"].Value, out var to) ? m.Groups["prefix"].Value + to : m.Value);
    }

    /// <summary>A host-names value: <c>name</c>, or <c>name:port</c> to publish only that container port on the same host port.</summary>
    public static (string Name, int? Port) SplitHostName(string value)
    {
        var trimmed = value.Trim();
        var colon = trimmed.LastIndexOf(':');
        return colon > 0 && int.TryParse(trimmed[(colon + 1)..], out var port) && port is > 0 and < 65536
            ? (trimmed[..colon], port)
            : (trimmed, null);
    }

    private static void RewriteSameOsUrls(IReadOnlyList<ComposeService> all, IReadOnlyDictionary<string, string> hostNames)
    {
        var url = new Regex(@"(?<scheme>https?)://(?:localhost|\$\{NAT_GATEWAY_IP\}):(?<port>\d+)", RegexOptions.IgnoreCase);
        foreach (var os in new[] { "windows", "linux" })
        {
            var group = all.Where(s => string.Equals(s.Os, os, StringComparison.OrdinalIgnoreCase)).ToList();
            var targets = new Dictionary<string, (string Name, string ContainerPort)>();
            foreach (var svc in group)
            {
                foreach (var mapping in svc.Ports)
                {
                    var parts = mapping.Split(':');
                    if (parts.Length == 2) targets[parts[0]] = (hostNames.TryGetValue(svc.Name, out var hostName) ? hostName : svc.Name, parts[1]);
                }
            }

            if (targets.Count == 0) continue;
            foreach (var svc in group)
            {
                foreach (var key in svc.Environment.Keys.ToList())
                {
                    svc.Environment[key] = url.Replace(svc.Environment[key], m =>
                        targets.TryGetValue(m.Groups["port"].Value, out var t)
                            ? $"{m.Groups["scheme"].Value}://{t.Name}:{t.ContainerPort}"
                            : m.Value);
                }
            }
        }
    }

    private static object ServiceNetworks(string networkName, string serviceName, IReadOnlyDictionary<string, List<string>>? networkAliases)
    {
        if (networkAliases is null || !networkAliases.TryGetValue(serviceName, out var aliases) || aliases.Count == 0)
            return new[] { networkName };
        return new Dictionary<string, object?> { [networkName] = new Dictionary<string, object?> { ["aliases"] = aliases } };
    }

    private static int ReadSyncWave(Dictionary<string, object?> doc) =>
        int.TryParse(GetString(doc, "metadata", "annotations", "argocd.argoproj.io/sync-wave"), out var wave) ? wave : 0;

    // Argo CD starts a sync wave only once every earlier wave is healthy; compose gets the same order for jobs in a later wave
    // (a later-wave job that calls an API must not run before that API is up). Same OS only: each OS runs its own compose project.
    private static void AddRuleDependencies(List<ComposeService> all, IReadOnlyDictionary<string, List<string>> dependsOn)
    {
        foreach (var svc in all.Where(s => dependsOn.ContainsKey(s.Name)))
        {
            foreach (var name in dependsOn[svc.Name])
            {
                var dep = all.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                                                  && string.Equals(s.Os, svc.Os, StringComparison.OrdinalIgnoreCase));
                if (dep is null || ReferenceEquals(dep, svc)) continue;
                svc.WaveDependsOn[dep.Name] = dep.IsJob ? "service_completed_successfully"
                    : dep.Healthcheck is not null ? "service_healthy" : "service_started";
            }
        }
    }

    private static void AddSyncWaveDependencies(List<ComposeService> all)
    {
        foreach (var job in all.Where(s => s.IsJob && !s.IsInitContainer))
        {
            foreach (var dep in all.Where(s => !s.IsInitContainer && s.Wave < job.Wave && !ReferenceEquals(s, job)
                                               && string.Equals(s.Os, job.Os, StringComparison.OrdinalIgnoreCase)))
            {
                job.WaveDependsOn[dep.Name] = dep.IsJob ? "service_completed_successfully"
                    : dep.Healthcheck is not null ? "service_healthy" : "service_started";
            }
        }
    }

    private sealed class ComposeService
    {
        public string Name { get; set; } = string.Empty;
        public string Workload { get; set; } = string.Empty;
        /// <summary>Container in the source workload this service came from.</summary>
        public string Container { get; set; } = string.Empty;
        public string Os { get; set; } = "linux";
        public string Image { get; set; } = string.Empty;
        public List<string> Ports { get; set; } = new();
        public Dictionary<string, string> Environment { get; set; } = new();
        public List<string> Volumes { get; set; } = new();
        public List<string> ExtraHosts { get; set; } = new();
        public HashSet<string> DependsOn { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>argocd.argoproj.io/sync-wave of the source workload (0 when absent).</summary>
        public int Wave { get; set; }
        /// <summary>Earlier-wave services this job must wait for, with their compose condition.</summary>
        public Dictionary<string, string> WaveDependsOn { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Restart { get; set; } = "unless-stopped";
        public bool IsJob { get; set; }
        /// <summary>True for K8s init containers converted to run-once compose services.</summary>
        public bool IsInitContainer { get; set; }
        /// <summary>Named compose volumes (from emptyDir) required by this service.</summary>
        public HashSet<string> NamedVolumeRefs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string>? Command { get; set; }
        public string? User { get; set; }
        public List<string>? Args { get; set; }
        public Dictionary<string, object?>? Healthcheck { get; set; }
        /// <summary>mem_limit, mem_reservation and cpus from the chart container's resources (empty when it sets none).</summary>
        public Dictionary<string, object?> Resources { get; set; } = new();
    }

    /// <summary>Carry each chart container's resources into its compose service (<c>--resource-limits</c>). Off by default: cloud sizes can be below what a local stack needs.</summary>
    public bool CarryResourceLimits { get; set; }

    private Dictionary<string, object?> ResourcesFor(Dictionary<string, object?> container, string serviceName, string os)
    {
        if (!CarryResourceLimits) return new();
        var skipped = new List<string>();
        var resources = ComposeResources.From(container.TryGetValue("resources", out var r) ? r : null, skipped);
        foreach (var value in skipped)
            _logger.LogWarning("event=dekompose.resources_skipped service={Service} value={Value} Not a Kubernetes quantity; the compose service gets no such limit.", serviceName, value);
        // Windows containers take a memory limit but no reservation.
        if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase)) resources.Remove("mem_reservation");
        return resources;
    }

    private List<string> BuildExtraHosts(RuleRuntimeContext runtimeContext, bool targetIsWindows)
    {
        if (!targetIsWindows)
        {
            return new List<string>();
        }

        return new List<string>();
    }


    private sealed class RuleRuntimeContext
    {
        private static readonly Regex CurlyTokenRegex = new(@"{{INFRA\[(?<infra>[^\]]+)\]\.(?:(?<scope>ENVIRONMENT)\[(?<key>[^\]]+)\]|(?<special>HOSTNAME))}}", RegexOptions.IgnoreCase);

        private readonly ILogger _logger;
        private readonly Dictionary<string, InfraServiceContext> _infra;
        // Names defined once per OS (e.g. a Linux and a Windows mssql); _infra holds the first as the primary.
        private readonly Dictionary<string, List<InfraServiceContext>> _infraVariants;
        private readonly HashSet<InfraServiceContext> _usedVariants;
        private readonly Dictionary<string, SecretEntry> _secrets;
        // Forward: listen port -> connect (high) port on NAT gateway (Windows → Linux)
        private readonly Dictionary<int, int> _portProxyPorts;
        // Reverse: listen port -> connect (high) port on WSL host interface (Linux → Windows)
        private readonly Dictionary<int, int> _reversePortProxyPorts;
        private readonly HashSet<string> _windowsWorkloads;
        private readonly HashSet<string> _keepLoopbackEnv = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _networkAliases = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _hostNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _hostNamePorts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _restartAfter = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _dependsOn = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _localServicePatterns;
        private readonly List<(string From, string To, HashSet<string> Env)> _urlOverrides;
        private readonly Func<int> _infraPortAllocator;
        private readonly Dictionary<string, string> _sharedInfra = new(StringComparer.OrdinalIgnoreCase);

        private RuleRuntimeContext(ILogger logger, Func<int> infraPortAllocator)
        {
            _logger = logger;
            _infra = new Dictionary<string, InfraServiceContext>(StringComparer.OrdinalIgnoreCase);
            _infraVariants = new Dictionary<string, List<InfraServiceContext>>(StringComparer.OrdinalIgnoreCase);
            _usedVariants = new HashSet<InfraServiceContext>();
            _secrets = new Dictionary<string, SecretEntry>(StringComparer.OrdinalIgnoreCase);
            _portProxyPorts = new Dictionary<int, int>();
            _reversePortProxyPorts = new Dictionary<int, int>();
            _windowsWorkloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _localServicePatterns = new List<string>();
            _urlOverrides = new List<(string, string, HashSet<string>)>();
            _infraPortAllocator = infraPortAllocator;
        }

        public bool KeepsLoopback(string envName) => _keepLoopbackEnv.Contains(envName);

        public IReadOnlyDictionary<string, List<string>> NetworkAliases => _networkAliases;
        public IReadOnlyDictionary<string, string> HostNames => _hostNames;
        public IReadOnlyDictionary<string, int> HostNamePorts => _hostNamePorts;
        public IReadOnlyDictionary<string, List<string>> RestartAfter => _restartAfter;
        public IReadOnlyDictionary<string, List<string>> DependsOn => _dependsOn;

        public bool IsWindowsWorkload(string workload) =>
            _windowsWorkloads.Any(pattern => workload.StartsWith(pattern, StringComparison.OrdinalIgnoreCase));

        private IEnumerable<InfraServiceContext> AllInfra =>
            _infra.Values.SelectMany(primary =>
                _infraVariants.TryGetValue(primary.Name, out var variants) ? variants : new List<InfraServiceContext> { primary });

        private InfraServiceContext? ResolveInfra(string name, bool preferWindows)
        {
            if (!_infra.TryGetValue(name, out var primary)) return null;
            if (_infraVariants.TryGetValue(name, out var variants))
            {
                return variants.FirstOrDefault(v => v.IsWindows == preferWindows) ?? primary;
            }
            return primary;
        }

        public IReadOnlyList<string> LocalServicePatterns => _localServicePatterns;
        public IReadOnlyList<(string From, string To, HashSet<string> Env)> UrlOverrides => _urlOverrides;
        public HashSet<string> InfraWithHealthcheck =>
            AllInfra.Where(i => i.Healthcheck is not null).Select(i => i.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        public static RuleRuntimeContext Build(IReadOnlyList<DekomposeRuleSet> ruleSets, ILogger logger, Func<int> infraPortAllocator)
        {
            var context = new RuleRuntimeContext(logger, infraPortAllocator);
            if (ruleSets is null) return context;

            foreach (var rule in ruleSets)
            {
                logger.LogInformation("Applying rule {Rule} with {InfraCount} infra entries and {SecretScopeCount} secret scopes.",
                    rule.Match,
                    rule.Infrastructure?.Count ?? 0,
                    rule.SecretKeyRefs?.Count ?? 0);
                context.AddInfrastructure(rule.Infrastructure);
                context.AddSecrets(rule.SecretKeyRefs);
                foreach (var (infraName, owner) in rule.SharedInfra)
                    if (!string.IsNullOrWhiteSpace(infraName) && !string.IsNullOrWhiteSpace(owner))
                        context._sharedInfra[infraName.Trim()] = owner.Trim().ToLowerInvariant();
                foreach (var keep in rule.KeepLoopbackEnv)
                    context._keepLoopbackEnv.Add(keep);
                foreach (var (service, deps) in rule.DependsOn)
                {
                    if (!context._dependsOn.TryGetValue(service, out var merged))
                        context._dependsOn[service] = merged = new List<string>();
                    foreach (var dep in deps ?? new List<string>())
                        if (!string.IsNullOrWhiteSpace(dep) && !merged.Contains(dep.Trim(), StringComparer.OrdinalIgnoreCase))
                            merged.Add(dep.Trim());
                }
                foreach (var (service, triggers) in rule.RestartAfter)
                {
                    if (!context._restartAfter.TryGetValue(service, out var merged))
                        context._restartAfter[service] = merged = new List<string>();
                    foreach (var trigger in triggers ?? new List<string>())
                        if (!string.IsNullOrWhiteSpace(trigger) && !merged.Contains(trigger.Trim(), StringComparer.OrdinalIgnoreCase))
                            merged.Add(trigger.Trim());
                }
                foreach (var (service, rawHostName) in rule.HostNames)
                {
                    if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(rawHostName)) continue;
                    var (hostName, hostPort) = SplitHostName(rawHostName);
                    context._hostNames[service.Trim()] = hostName;
                    if (hostPort is { } port) context._hostNamePorts[service.Trim()] = port;
                    else context._hostNamePorts.Remove(service.Trim());
                    if (!context._networkAliases.TryGetValue(service.Trim(), out var aliasList))
                        context._networkAliases[service.Trim()] = aliasList = new List<string>();
                    if (!aliasList.Contains(hostName, StringComparer.OrdinalIgnoreCase))
                        aliasList.Add(hostName);
                }
                foreach (var (service, aliases) in rule.NetworkAliases)
                {
                    if (!context._networkAliases.TryGetValue(service, out var merged))
                        context._networkAliases[service] = merged = new List<string>();
                    foreach (var alias in aliases ?? new List<string>())
                        if (!string.IsNullOrWhiteSpace(alias) && !merged.Contains(alias.Trim(), StringComparer.OrdinalIgnoreCase))
                            merged.Add(alias.Trim());
                }

                if (rule.WindowsWorkloads is { Count: > 0 })
                {
                    foreach (var w in rule.WindowsWorkloads)
                        context._windowsWorkloads.Add(w);
                }
                if (rule.LocalServiceMatch is { Count: > 0 })
                {
                    foreach (var p in rule.LocalServiceMatch)
                        if (!string.IsNullOrWhiteSpace(p))
                            context._localServicePatterns.Add(p.Trim());
                }
                if (rule.UrlOverrides is { Count: > 0 })
                {
                    foreach (var o in rule.UrlOverrides)
                        if (!string.IsNullOrWhiteSpace(o.From))
                            context._urlOverrides.Add((o.From, o.To ?? string.Empty, new HashSet<string>((o.Env ?? new()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase)));
                }
            }

            logger.LogInformation("Initialized rule runtime context with {InfraCount} infra definitions and {SecretCount} secrets.",
                context._infra.Count,
                context._secrets.Count);
            return context;
        }

        private void AddInfrastructure(IEnumerable<DekomposeInfraDefinition>? definitions)
        {
            if (definitions is null) return;
            foreach (var def in definitions)
            {
                if (string.IsNullOrWhiteSpace(def.Name))
                {
                    continue;
                }
                var hasImage = !string.IsNullOrWhiteSpace(def.Image);
                var hasBuild = def.Build is not null && def.Build.Count > 0;
                if (!hasImage && !hasBuild)
                {
                    continue;
                }
                var context = new InfraServiceContext(def, this, _infraPortAllocator);
                if (_infra.TryGetValue(def.Name, out var existing) && existing.IsWindows != context.IsWindows)
                {
                    if (!_infraVariants.TryGetValue(def.Name, out var variants))
                    {
                        variants = new List<InfraServiceContext> { existing };
                        _infraVariants[def.Name] = variants;
                    }
                    variants.RemoveAll(v => v.IsWindows == context.IsWindows);
                    variants.Add(context);
                    continue;
                }

                _infra[def.Name] = context;
                if (_infraVariants.TryGetValue(def.Name, out var sameOs))
                {
                    sameOs.RemoveAll(v => v.IsWindows == context.IsWindows);
                    sameOs.Add(context);
                }
            }
        }

        private void AddSecrets(Dictionary<string, List<DekomposeSecretDefinition>>? scopes)
        {
            if (scopes is null) return;
            foreach (var scope in scopes.Values)
            {
                if (scope is null) continue;
                foreach (var secret in scope)
                {
                    if (string.IsNullOrWhiteSpace(secret.Name)) continue;
                    var entry = BuildSecretEntry(secret);
                    if (entry is not null)
                    {
                        _secrets[secret.Name] = entry;
                    }
                }
            }
        }

        private SecretEntry? BuildSecretEntry(DekomposeSecretDefinition secret)
        {
            if (string.Equals(secret.Type, "file", StringComparison.OrdinalIgnoreCase))
            {
                if (!secret.Options.TryGetValue("filename", out var fileName) || string.IsNullOrWhiteSpace(fileName))
                {
                    _logger.LogWarning("File secret '{SecretName}' is missing a filename option.", secret.Name);
                    return null;
                }

                secret.Options.TryGetValue("value", out var rawValue);
                var useKubernetesLayout = true;
                if (secret.Options.TryGetValue("kubernetes-layout", out var layoutValue) &&
                    bool.TryParse(layoutValue, out var parsedLayout))
                {
                    useKubernetesLayout = parsedLayout;
                }

                var convertFromBase64 = true;
                if (secret.Options.TryGetValue("convert_from_base64", out var base64Flag) &&
                    bool.TryParse(base64Flag, out var parsedBase64))
                {
                    convertFromBase64 = parsedBase64;
                }

                return new SecretEntry
                {
                    File = new FileSecretEntry(
                        fileName.Trim(),
                        rawValue,
                        convertFromBase64,
                        useKubernetesLayout)
                };
            }

            if (string.Equals(secret.Type, "literal", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(secret.Type))
            {
                if (secret.Options.TryGetValue("value", out var literal))
                {
                    return new SecretEntry { Literal = literal };
                }

                _logger.LogWarning("Literal secret '{SecretName}' is missing a value option.", secret.Name);
                return null;
            }

            _logger.LogWarning("Unsupported secret type '{Type}' for '{SecretName}'.", secret.Type, secret.Name);
            return null;
        }

        public (string? Value, IReadOnlyCollection<string> InfraDependencies) ResolveSecretValue(string? secretName, string? key, string? targetOs)
        {
            SecretEntry? entry = null;
            string? resolvedName = null;

            if (!string.IsNullOrWhiteSpace(key) && _secrets.TryGetValue(key, out entry))
            {
                resolvedName = key;
            }
            else if (!string.IsNullOrWhiteSpace(secretName) && _secrets.TryGetValue(secretName, out entry))
            {
                resolvedName = secretName;
            }

            if (entry is null)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    _logger.LogWarning("No secret value configured for key '{SecretKey}'.", key);
                }
                else if (!string.IsNullOrWhiteSpace(secretName))
                {
                    _logger.LogWarning("No secret value configured for secret '{SecretName}'.", secretName);
                }
                return (null, Array.Empty<string>());
            }

            var dependencies = entry.Literal is not null
                ? GetReferencedInfraNames(entry.Literal)
                : Array.Empty<string>();

            if (entry.Literal is not null)
            {
                return (Detokenize(entry.Literal, targetOs), dependencies);
            }

            if (entry.File is not null)
            {
                _logger.LogWarning("Secret '{SecretName}' is file-based and cannot be used as a literal value.", resolvedName);
            }

            return (null, dependencies);
        }

        public SecretFileMaterialization? ResolveSecretFile(string? secretName, string outputDirectory)
        {
            if (string.IsNullOrWhiteSpace(secretName))
            {
                _logger.LogWarning("Volume references a secret without a name.");
                return null;
            }

            if (!_secrets.TryGetValue(secretName, out var entry) || entry.File is null)
            {
                _logger.LogWarning("No file secret configured for '{SecretName}'.", secretName);
                return null;
            }

            var fileEntry = entry.File;
            return MaterializeFileSecretInternal(secretName, fileEntry, outputDirectory, fileEntry.UseKubernetesLayout);
        }

        private SecretFileMaterialization? MaterializeFileSecretInternal(
            string secretName,
            FileSecretEntry fileEntry,
            string outputDirectory,
            bool kubernetesLayout)
        {
            if (string.IsNullOrWhiteSpace(fileEntry.RawValue))
            {
                _logger.LogWarning("File secret '{SecretName}' has no value to materialize.", secretName);
                return null;
            }

            try
            {
                var relativeDirectory = BuildSecretRelativeDirectory(secretName);
                var dataRelativePath = ResolveDataRelativePath(fileEntry, kubernetesLayout);
                var publishRelativePath = ResolvePublishRelativePath(fileEntry, kubernetesLayout);

                var dataFullPath = CombineAndEnsureSecretPath(outputDirectory, relativeDirectory, dataRelativePath);
                if (!File.Exists(dataFullPath))
                {
                    var dataBytes = ResolveSecretBytes(fileEntry, secretName);
                    if (dataBytes is null)
                    {
                        return null;
                    }
                    File.WriteAllBytes(dataFullPath, dataBytes);
                }

                if (!string.IsNullOrWhiteSpace(publishRelativePath) &&
                    !string.Equals(publishRelativePath, dataRelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    var publishFullPath = CombineAndEnsureSecretPath(outputDirectory, relativeDirectory, publishRelativePath);
                    if (!File.Exists(publishFullPath))
                    {
                        File.Copy(dataFullPath, publishFullPath, overwrite: false);
                    }
                }

                fileEntry.MaterializedFullPath = dataFullPath;
                fileEntry.MaterializedRelativeDirectory = relativeDirectory;
                fileEntry.MaterializedRelativeDataFilePath = dataRelativePath;
                var published = string.IsNullOrWhiteSpace(publishRelativePath) ? dataRelativePath : publishRelativePath;

                return new SecretFileMaterialization(published, relativeDirectory, dataRelativePath, dataFullPath);
            }
            catch (FormatException ex)
            {
                _logger.LogWarning(ex, "File secret '{SecretName}' contains invalid base64 data.", secretName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to materialize file secret '{SecretName}'.", secretName);
            }

            return null;
        }

        private byte[]? ResolveSecretBytes(FileSecretEntry entry, string secretName)
        {
            try
            {
                if (entry.IsBase64)
                {
                    return Convert.FromBase64String(entry.RawValue ?? string.Empty);
                }

                return Encoding.UTF8.GetBytes(entry.RawValue ?? string.Empty);
            }
            catch (FormatException ex)
            {
                _logger.LogWarning(ex, "File secret '{SecretName}' contains invalid base64 data.", secretName);
                return null;
            }
        }

        private static string ResolveDataRelativePath(FileSecretEntry entry, bool kubernetesLayout)
        {
            if (kubernetesLayout)
            {
                return NormalizeRelativePath(Path.Combine("..data", entry.FileName));
            }

            return NormalizeRelativePath(entry.FileName);
        }

        private static string ResolvePublishRelativePath(FileSecretEntry entry, bool kubernetesLayout)
        {
            return NormalizeRelativePath(entry.FileName);
        }

        private static string CombineAndEnsureSecretPath(string outputDirectory, string relativeDirectory, string relativePath)
        {
            var combined = Path.Combine(
                outputDirectory,
                relativeDirectory,
                NormalizeRelativePath(relativePath));
            var parent = Path.GetDirectoryName(combined);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }

            return combined;
        }

        private static string NormalizeRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            var segments = path
                .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => segment == ".." ? throw new InvalidOperationException("Relative paths cannot traverse outside the secret directory.") : segment)
                .ToArray();

            if (segments.Length == 0) return string.Empty;
            return Path.Combine(segments);
        }


        public string Detokenize(string value, string? targetOs = null)
        {
            if (string.IsNullOrEmpty(value)) return value;

            return CurlyTokenRegex.Replace(value, match => ReplaceToken(match, targetOs));
        }

        public IReadOnlyCollection<string> GetReferencedInfraNames(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return Array.Empty<string>();
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in CurlyTokenRegex.Matches(value))
            {
                var infraName = match.Groups["infra"].Value;
                if (string.IsNullOrWhiteSpace(infraName)) continue;
                if (_infra.TryGetValue(infraName, out var context))
                {
                    referenced.Add(context.Name);
                }
            }
            if (referenced.Count == _infra.Count) return referenced;

            foreach (var context in _infra.Values)
            {
                if (referenced.Contains(context.Name)) continue;
                if (InfraNameAppearsInValue(value, context.Name))
                {
                    referenced.Add(context.Name);
                    if (referenced.Count == _infra.Count)
                    {
                        break;
                    }
                }
            }

            return referenced;
        }

        /// <summary>
        /// Returns infra service name → first container port mappings so that
        /// <see cref="RemapServiceUrls"/> can rewrite bare infra hostnames
        /// (e.g. "mssql") to the correct host for cross-OS communication.
        /// </summary>
        public IReadOnlyDictionary<string, int> GetInfraPortMap()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var infra in _infra.Values)
            {
                foreach (var portSpec in infra.Ports)
                {
                    // Format: "hostPort:containerPort"
                    var parts = portSpec.Split(':');
                    if (parts.Length == 2 &&
                        int.TryParse(parts[0], out var hostPort) &&
                        int.TryParse(parts[1], out var containerPort))
                    {
                        if (!map.ContainsKey(infra.Name))
                            map[infra.Name] = containerPort; // use container port for service identity
                        break;
                    }
                }
            }
            return map;
        }

        /// <summary>
        /// In a mixed render, keeps only the owner OS instance of each shared infra name so both OSes use one store.
        /// Returns the shared names kept on Windows, which Linux callers reach through the reverse proxy.
        /// </summary>
        public IReadOnlySet<string> ApplySharedInfra(bool mixedRender)
        {
            var windowsOwned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!mixedRender) return windowsOwned;
            foreach (var (name, owner) in _sharedInfra)
            {
                if (owner is not ("linux" or "windows"))
                {
                    _logger.LogWarning("level=warn event=SharedInfra.Ignored key=shared-infra target={Infra} status='owner {Owner} is not linux or windows' fallback=per-os-instances", name, owner);
                    continue;
                }
                var ownerIsWindows = owner == "windows";
                if (!_infraVariants.TryGetValue(name, out var variants)) continue;
                var kept = variants.FirstOrDefault(v => v.IsWindows == ownerIsWindows);
                if (kept is null)
                {
                    _logger.LogWarning("level=warn event=SharedInfra.Ignored key=shared-infra target={Infra} status='no {Owner} instance defined' fallback=per-os-instances", name, owner);
                    continue;
                }
                _infra[name] = kept;
                _infraVariants.Remove(name);
                if (ownerIsWindows)
                {
                    windowsOwned.Add(name);
                    foreach (var portDef in kept.Ports)
                        if (TryParseContainerPort(portDef, out var containerPort, out var hostPort))
                        {
                            RegisterReversePortProxyPort(containerPort, hostPort);
                            RegisterReversePortProxyPort(hostPort, hostPort);
                        }
                }
                _logger.LogInformation("Shared infra {Infra} runs once on {Owner}; services on the other OS reach it across the OS boundary.", name, owner);
            }
            return windowsOwned;
        }

        public IReadOnlyCollection<string> GetInfraNamesForOs(bool isWindows)
        {
            return AllInfra
                .Where(context => context.IsWindows == isWindows)
                .Select(context => context.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public bool IsInfraCompatible(string infraName, bool serviceIsWindows)
        {
            if (string.IsNullOrWhiteSpace(infraName)) return false;
            var context = ResolveInfra(infraName, serviceIsWindows);
            if (context is null || context.IsWindows != serviceIsWindows) return false;
            _usedVariants.Add(context);
            return true;
        }

        private static bool InfraNameAppearsInValue(string value, string infraName)
        {
            if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(infraName)) return false;
            var pattern = $@"(?<![A-Za-z0-9_.-]){Regex.Escape(infraName)}(?![A-Za-z0-9_.-])";
            return Regex.IsMatch(value, pattern, RegexOptions.IgnoreCase);
        }

        private string ReplaceToken(Match match, string? targetOs)
        {
            var infraName = match.Groups["infra"].Value;
            var context = ResolveInfra(infraName, string.Equals(targetOs, "windows", StringComparison.OrdinalIgnoreCase));
            if (context is null)
            {
                _logger.LogWarning("Token references unknown infra '{Infra}'.", infraName);
                return match.Value;
            }

            if (match.Groups["scope"].Success)
            {
                var key = match.Groups["key"].Value;
                if (!context.Environment.TryGetValue(key, out var replacement))
                {
                    _logger.LogWarning("Token references unknown environment '{Key}' on infra '{Infra}'.", key, infraName);
                    return match.Value;
                }

                return replacement;
            }

            if (match.Groups["special"].Success)
            {
                return ResolveHostToken(context, targetOs) ?? match.Value;
            }

            return match.Value;
        }

        private string? ResolveHostToken(InfraServiceContext context, string? targetOs)
        {
            if (string.Equals(targetOs, "windows", StringComparison.OrdinalIgnoreCase) && !context.IsWindows)
            {
                return NatGatewayPlaceholder;
            }
            if (string.Equals(targetOs, "linux", StringComparison.OrdinalIgnoreCase) && context.IsWindows)
            {
                return WslHostPlaceholder;
            }
            return context.Name;
        }

        public async Task EmitInfraAsync(string outputDirectory, string networkName, ISerializer serializer, CancellationToken cancellationToken)
        {
            foreach (var infra in AllInfra)
            {
                var hasVariants = _infraVariants.TryGetValue(infra.Name, out var variants) && variants.Count > 1;
                if (hasVariants && !_usedVariants.Contains(infra)) continue;
                await infra.EmitAsync(outputDirectory, networkName, serializer, cancellationToken);
            }
        }

        public void RegisterPortProxyPorts(IEnumerable<string>? ports)
        {
            if (ports is null) return;

            foreach (var portDef in ports)
            {
                // portDef is "highPort:containerPort" — listenPort=containerPort, connectPort=highPort
                if (TryParseContainerPort(portDef, out var containerPort, out var hostPort)
                    && containerPort > 0 && hostPort > 0)
                {
                    _portProxyPorts[containerPort] = hostPort;
                }
            }
        }

        // Returns listenPort -> connectPort mapping (forward: NAT gateway, Windows → Linux)
        public IReadOnlyDictionary<int, int> GetPortProxyPorts() => _portProxyPorts;

        // Returns listenPort -> connectPort mapping (reverse: WSL host, Linux → Windows)
        public IReadOnlyDictionary<int, int> GetReversePortProxyPorts() => _reversePortProxyPorts;

        public void RegisterReversePortProxyPort(int containerPort, int hostPort)
        {
            if (containerPort > 0 && hostPort > 0)
                _reversePortProxyPorts.TryAdd(containerPort, hostPort);
        }

        public IList<object> GetInfraSummaries()
        {
            var list = new List<object>();
            foreach (var infra in _infra.Values)
            {
                list.Add(new
                {
                    infra.Name,
                    infra.Image,
                    infra.ComposeFile
                });
            }
            return list;
        }

        private sealed class InfraServiceContext
        {
            private readonly RuleRuntimeContext _runtimeContext;

            public InfraServiceContext(DekomposeInfraDefinition definition, RuleRuntimeContext runtimeContext, Func<int> infraPortAllocator)
            {
                _runtimeContext = runtimeContext;
                Name = definition.Name;
                Image = definition.Image;
                Command = definition.Command;
                Environment = new Dictionary<string, string>(definition.Environment ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
                // Remap well-known container ports to random high host ports to avoid WSL2 port reservation conflicts.
                // "1433:1433" becomes e.g. "43210:1433". portproxy then listens on NAT:1433 -> 127.0.0.1:43210.
                Ports = RemapPorts(definition.Ports, infraPortAllocator);
                Volumes = new List<string>(definition.Volumes ?? new List<string>());
                Healthcheck = definition.Healthcheck is null || definition.Healthcheck.Count == 0
                    ? null
                    : new Dictionary<string, object?>(definition.Healthcheck, StringComparer.OrdinalIgnoreCase);
                Build = definition.Build is null || definition.Build.Count == 0
                    ? null
                    : new Dictionary<string, object?>(definition.Build, StringComparer.OrdinalIgnoreCase);
                IsWindows = string.Equals(definition.Os, "windows", StringComparison.OrdinalIgnoreCase);
                // The NAT gateway proxy reaches Linux infra in WSL; a Windows variant's host port is not there.
                if (!IsWindows) _runtimeContext.RegisterPortProxyPorts(Ports);
                OsSegment = string.IsNullOrWhiteSpace(definition.Os)
                    ? "infra"
                    : SanitizeSegment(definition.Os, "infra").ToLowerInvariant();
                ComposeFile = string.IsNullOrWhiteSpace(definition.ComposeFile)
                    ? $"docker-compose.{SanitizeSegment(Name, "infra")}.{OsSegment}.yml"
                    : definition.ComposeFile;

            }

            public const string InfraLabel = "crosspose.infra";

            internal static string? NamedVolumeSource(string entry)
            {
                var parts = entry.Split(':');
                if (parts.Length < 2 || parts[0].Length == 0 || parts[0].IndexOfAny(['/', '\\', '.', '~', '$']) >= 0) return null;
                return parts[0];
            }

            public string Name { get; }
            public string Image { get; }
            public Dictionary<string, object?>? Build { get; }
            public string? Command { get; }
            public Dictionary<string, string> Environment { get; }
            public List<string> Ports { get; }
            public List<string> Volumes { get; }
            public Dictionary<string, object?>? Healthcheck { get; }
            public string ComposeFile { get; }
            private string OsSegment { get; }
            public bool IsWindows { get; }
            private string TargetOs => IsWindows ? "windows" : "linux";

            private Dictionary<string, string> DetokenizeEnvironment()
            {
                var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in Environment)
                {
                    var detokenized = _runtimeContext.Detokenize(kvp.Value, TargetOs);
                    resolved[kvp.Key] = detokenized;
                }
                return resolved;
            }

            /// <summary>
            /// Rewrites each port definition so the host side uses a random high port.
            /// "1433:1433" → "43210:1433". Already-high host ports (>=40000) are left as-is.
            /// </summary>
            private static List<string> RemapPorts(IEnumerable<string> ports, Func<int> allocator)
            {
                var result = new List<string>();
                foreach (var p in ports)
                {
                    if (TryParseContainerPort(p, out var containerPort, out var hostPort) && hostPort < 40000)
                    {
                        result.Add($"{allocator()}:{containerPort}");
                    }
                    else
                    {
                        result.Add(p);
                    }
                }
                return result;
            }

            // The classic (Windows) builder ignores dockerfile_inline, so write it out as a real Dockerfile.
            private async Task<Dictionary<string, object?>> MaterializeInlineDockerfileAsync(string outputDirectory, CancellationToken cancellationToken)
            {
                var build = new Dictionary<string, object?>(Build!, StringComparer.OrdinalIgnoreCase);
                if (!build.TryGetValue("dockerfile_inline", out var inline) || string.IsNullOrWhiteSpace(inline?.ToString()))
                {
                    return build;
                }

                var fileName = $"Dockerfile.{SanitizeSegment(Name, "infra")}.{OsSegment}";
                await File.WriteAllTextAsync(Path.Combine(outputDirectory, fileName), inline!.ToString()!, cancellationToken);
                build.Remove("dockerfile_inline");
                build["dockerfile"] = fileName;
                return build;
            }

            public async Task EmitAsync(string outputDirectory, string networkName, ISerializer serializer, CancellationToken cancellationToken)
            {
                if (string.IsNullOrWhiteSpace(Image) && (Build is null || Build.Count == 0)) return;

                var service = new Dictionary<string, object?>
                {
                    ["networks"] = new[] { networkName },
                    ["restart"] = "on-failure",
                    ["labels"] = new Dictionary<string, string> { [InfraLabel] = "true" }
                };
                if (!string.IsNullOrWhiteSpace(Image))
                {
                    service["image"] = Image;
                }
                if (Build is not null && Build.Count > 0)
                {
                    service["build"] = await MaterializeInlineDockerfileAsync(outputDirectory, cancellationToken);
                }

                if (!string.IsNullOrWhiteSpace(Command)) service["command"] = Command;
                if (Environment.Count > 0)
                {
                    var resolved = DetokenizeEnvironment();
                    if (resolved.Count > 0)
                    {
                        service["environment"] = QuotedEnvironment.From(resolved);
                    }
                }
                if (Ports.Count > 0) service["ports"] = Ports;
                if (Volumes.Count > 0) service["volumes"] = Volumes;
                if (Healthcheck is not null && Healthcheck.Count > 0)
                {
                    service["healthcheck"] = Healthcheck;
                }

                object? infraNetworkDef = IsWindows
                    ? new Dictionary<string, object?> { ["external"] = true, ["name"] = "nat" }
                    : (object?)new { };

                var compose = new Dictionary<string, object?>
                {
                    ["services"] = new Dictionary<string, object?> { [Name] = service },
                    ["networks"] = new Dictionary<string, object?> { [networkName] = infraNetworkDef }
                };
                // Named volumes keep infra data (a seeded database) when compose recreates the container.
                var named = Volumes.Select(NamedVolumeSource).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                if (named.Count > 0) compose["volumes"] = named.ToDictionary(v => v, _ => (object?)new Dictionary<string, object?>());

                var path = Path.Combine(outputDirectory, ComposeFile);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, serializer.Serialize(compose), cancellationToken);
            }

        }

        private sealed class SecretEntry
        {
            public string? Literal { get; init; }
            public FileSecretEntry? File { get; init; }
        }

        private sealed class FileSecretEntry
        {
            public FileSecretEntry(string fileName, string? rawValue, bool isBase64, bool useKubernetesLayout)
            {
                FileName = fileName;
                RawValue = rawValue;
                IsBase64 = isBase64;
                UseKubernetesLayout = useKubernetesLayout;
            }

            public string FileName { get; }
            public string? RawValue { get; }
            public bool IsBase64 { get; }
            public bool UseKubernetesLayout { get; }
            public string? MaterializedFullPath { get; set; }
            public string? MaterializedRelativeDirectory { get; set; }
            public string? MaterializedRelativeDataFilePath { get; set; }
        }

        public sealed record SecretFileMaterialization(string RelativeFilePath, string RelativeDirectory, string? RelativeDataFilePath, string FullPath);

        private static bool IsWindowsOs(string? os) =>
            string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);

        private static bool TryParseHostPort(string? definition, out int hostPort)
        {
            hostPort = 0;
            if (string.IsNullOrWhiteSpace(definition)) return false;

            var parts = definition.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return false;

            string candidate;
            if (parts.Length == 1)
            {
                candidate = parts[0];
            }
            else
            {
                candidate = parts[^2];
            }

            return int.TryParse(candidate, out hostPort);
        }

        /// <summary>
        /// Parses "hostPort:containerPort" into both parts.
        /// For single-token definitions containerPort == hostPort.
        /// </summary>
        private static bool TryParseContainerPort(string? definition, out int containerPort, out int hostPort)
        {
            containerPort = 0;
            hostPort = 0;
            if (string.IsNullOrWhiteSpace(definition)) return false;

            var parts = definition.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return false;

            if (parts.Length == 1)
            {
                if (!int.TryParse(parts[0], out var port)) return false;
                containerPort = port;
                hostPort = port;
                return true;
            }

            // last token is containerPort, second-to-last is hostPort
            if (!int.TryParse(parts[^1], out containerPort)) return false;
            if (!int.TryParse(parts[^2], out hostPort)) return false;
            return true;
        }
    }
}
