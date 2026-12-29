using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Crosspose.Core.Deployment;
using Crosspose.Core.Dev;
using Crosspose.Core.Diagnostics;
using YamlDotNet.Serialization;
using Crosspose.Core.Networking;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crosspose.Core.Orchestration;

public sealed class ComposeOrchestrator
{
    private readonly IContainerPlatformRunner _dockerRunner;
    private readonly IContainerPlatformRunner _podmanRunner;
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ProcessRunner _processRunner;

    public ComposeOrchestrator(IContainerPlatformRunner dockerRunner, IContainerPlatformRunner podmanRunner, ILoggerFactory loggerFactory)
    {
        _dockerRunner = dockerRunner;
        _podmanRunner = podmanRunner;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<ComposeOrchestrator>();
        _processRunner = new ProcessRunner(_loggerFactory.CreateLogger<ProcessRunner>());
    }

    [SupportedOSPlatform("windows")]
    public async Task<ComposeExecutionResult> ExecuteAsync(ComposeExecutionRequest request, CancellationToken cancellationToken = default)
    {
        using var layout = ComposeProjectLoader.Load(request.SourcePath, request.Workload);
        if (layout.WindowsFiles.Count == 0 && layout.LinuxFiles.Count == 0)
        {
            throw new InvalidOperationException($"No compose files found for workload '{request.Workload ?? "all"}' in {request.SourcePath}.");
        }

        if (request.Action == ComposeAction.Up)
        {
            // Register port-proxy requirements from conversion-report.yaml so that
            // Doctor checks are available without requiring a separate Definitions deploy step.
            var requirements = PortProxyRequirementLoader.Load(request.SourcePath);
            if (requirements.Count > 0)
            {
                var keys = requirements
                    .Where(r => r.Port > 0)
                    .Select(r => Configuration.PortProxyKey.Format(r.Port, r.ConnectPort, r.Network))
                    .Distinct(System.StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Configuration.DoctorCheckRegistrar.EnsureChecks(keys);
            }

            if (layout.WindowsFiles.Count > 0)
            {
                await PruneOrphanedDekomposNetworksAsync(cancellationToken).ConfigureAwait(false);
            }

            // Substitute ${NAT_GATEWAY_IP} in mounted configmap files so that cross-OS service
            // URLs (e.g. Linux → Windows) are resolved to the actual gateway IP at container start.
            var network = GetPreferredNetwork(layout.RootPath) ?? TryResolveNetworkFromComposeFiles(layout);
            if (!string.IsNullOrWhiteSpace(network))
            {
                var gateway = await ResolveNatGatewayAsync(network!, layout, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(gateway))
                {
                    SubstituteNatGatewayInConfigmaps(request.SourcePath, gateway!);
                }
            }
        }

        var devOverlays = DevOverlayResolver.Resolve(
            layout.RootPath,
            layout.WindowsFiles.Concat(layout.LinuxFiles).Select(f => f.Workload).Distinct(StringComparer.OrdinalIgnoreCase),
            _logger);

        Task<PlatformCommandResult>? dockerTask = null;
        Task<PlatformCommandResult>? podmanTask = null;

        var effectiveProjectName = request.ProjectName ?? layout.ProjectName;

        if (request.Action == ComposeAction.Up && layout.WindowsFiles.Count > 0 && request.Platform is null or ComposePlatform.Docker && OperatingSystem.IsWindows())
        {
            try
            {
                await PortProxyApplicator.RemoveStaleReverseRulesAsync(_processRunner, _loggerFactory.CreateLogger("crosspose.portproxy"), layout.RootPath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("event=portproxy.reverse_stale_check_failed error={Error}", ex.Message);
            }
        }

        IReadOnlyList<PortHolder> portsInUse = [];
        if (request.Action == ComposeAction.Up)
        {
            portsInUse = await FindPortHoldersAsync(layout, effectiveProjectName, request.Platform, cancellationToken).ConfigureAwait(false);
        }

        if (layout.WindowsFiles.Count > 0 && request.Platform is null or ComposePlatform.Docker)
        {
            dockerTask = RunComposeAsync(
                _dockerRunner,
                layout,
                layout.WindowsFiles,
                effectiveProjectName,
                request,
                ComposePlatform.Docker,
                devOverlays,
                cancellationToken);
        }

        if (layout.LinuxFiles.Count > 0 && request.Platform is null or ComposePlatform.Podman)
        {
            podmanTask = RunComposeAsync(
                _podmanRunner,
                layout,
                layout.LinuxFiles,
                effectiveProjectName,
                request,
                ComposePlatform.Podman,
                devOverlays,
                cancellationToken);
        }

        if (dockerTask is null && podmanTask is null)
        {
            throw new InvalidOperationException("No compose tasks were scheduled.");
        }

        var running = new List<Task>();
        if (dockerTask is not null) running.Add(dockerTask);
        if (podmanTask is not null) running.Add(podmanTask);

        await Task.WhenAll(running).ConfigureAwait(false);

        var dockerResult = dockerTask?.Result;
        var podmanResult = podmanTask?.Result;

        var portProxyFixRequired = false;
        if (request.Action == ComposeAction.Up && NeedsCrossOsPortProxy(layout))
        {
            var applyResult = await PortProxyApplicator.TryApplyAsync(
                _processRunner,
                _loggerFactory.CreateLogger("crosspose.portproxy"),
                cancellationToken,
                layout.RootPath).ConfigureAwait(false);

            if (applyResult.Kind == PortProxyApplyResult.ResultKind.ElevationRequired)
            {
                _logger.LogInformation(
                    "Portproxy rules need to be applied — relaunch Doctor as Administrator to configure networking.");
                portProxyFixRequired = true;
            }
            else if (applyResult.Kind == PortProxyApplyResult.ResultKind.Applied)
            {
                _logger.LogInformation("Portproxy rules applied: {Message}", applyResult.Message);
            }
            else if (applyResult.Kind == PortProxyApplyResult.ResultKind.Failure)
            {
                _logger.LogWarning("Portproxy rule application failed: {Message}", applyResult.Message);
            }
        }

        return new ComposeExecutionResult(dockerResult, podmanResult)
        {
            PortProxyFixRequired = portProxyFixRequired,
            PortsInUse = portsInUse
        };
    }

    private async Task<IReadOnlyList<PortHolder>> FindPortHoldersAsync(ComposeProjectLayout layout, string projectName, ComposePlatform? platform, CancellationToken cancellationToken)
    {
        try
        {
            var files = layout.WindowsFiles.Where(_ => platform is null or ComposePlatform.Docker)
                .Concat(layout.LinuxFiles.Where(_ => platform is null or ComposePlatform.Podman));
            var wanted = ComposeEndpoints.Describe(files.Select(f => System.IO.File.ReadAllText(f.FullPath)));
            if (wanted.Count == 0) return [];

            var running = new List<ContainerProcessInfo>();
            foreach (var (runner, needed) in new[] { (_podmanRunner, layout.LinuxFiles.Count > 0), (_dockerRunner, layout.WindowsFiles.Count > 0) })
            {
                if (!needed) continue;
                try { running.AddRange(await runner.GetContainersDetailedAsync(includeAll: false, cancellationToken).ConfigureAwait(false)); }
                catch (Exception ex) { _logger.LogDebug(ex, "event=compose.port_check.list_failed"); }
            }

            var own = HostPortHolders.OwnPorts(running, projectName);
            var holders = HostPortHolders.FromContainers(wanted, running, projectName);
            if (OperatingSystem.IsWindows())
            {
                var listening = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet();
                var open = wanted.Where(w => listening.Contains(w.HostPort) && !own.Contains(w.HostPort) && holders.All(h => h.Port != w.HostPort))
                    .GroupBy(w => w.HostPort).Select(g => g.First()).ToList();
                if (open.Count > 0)
                {
                    var netstat = await _processRunner.RunAsync("netstat", "-ano -p TCP", cancellationToken: cancellationToken).ConfigureAwait(false);
                    var pids = HostPortHolders.ParseNetstat(netstat.StandardOutput);
                    foreach (var w in open)
                    {
                        if (!pids.TryGetValue(w.HostPort, out var pid)) { holders.Add(new PortHolder(w.HostPort, w.Service, "another program")); continue; }
                        var tasklist = await _processRunner.RunAsync("tasklist", $"/FI \"PID eq {pid}\" /FO CSV /NH", cancellationToken: cancellationToken).ConfigureAwait(false);
                        var name = HostPortHolders.ParseTasklistName(tasklist.StandardOutput) ?? "a process";
                        var where = name.ToLowerInvariant() switch
                        {
                            "wslrelay.exe" => ", forwarding a program inside WSL",
                            "com.docker.backend.exe" => ", a Docker Desktop container",
                            _ => string.Empty
                        };
                        holders.Add(new PortHolder(w.HostPort, w.Service, $"{name} (pid {pid}{where})"));
                    }
                }
            }

            foreach (var h in holders)
                _logger.LogWarning("event=compose.port_in_use project={Project} port={Port} service={Service} holder={Holder}", projectName, h.Port, h.Service, h.Holder);
            return holders;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("event=compose.port_check_failed project={Project} error={Error}", projectName, ex.Message);
            return [];
        }
    }

    private void LogEndpoints(ComposeProjectLayout layout)
    {
        try
        {
            var yamls = layout.WindowsFiles.Concat(layout.LinuxFiles).Select(f => System.IO.File.ReadAllText(f.FullPath));
            foreach (var e in ComposeEndpoints.Describe(yamls).OrderBy(e => e.Service, StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Endpoint {Service}: http://localhost:{HostPort} (container port {ContainerPort})", e.Service, e.HostPort, e.ContainerPort);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not list published endpoints");
        }
    }

    internal static bool NeedsCrossOsPortProxy(ComposeProjectLayout layout)
        => layout.WindowsFiles.Count > 0 && layout.LinuxFiles.Count > 0;

    private async Task<PlatformCommandResult> RunComposeAsync(
        IContainerPlatformRunner runner,
        ComposeProjectLayout layout,
        IReadOnlyList<ComposeFileEntry> files,
        string projectName,
        ComposeExecutionRequest request,
        ComposePlatform platform,
        DevOverlaySet devOverlays,
        CancellationToken cancellationToken)
    {
        if (files.Count == 0) throw new ArgumentException("No compose files were provided.", nameof(files));

        // For Podman start/restart: use "up --force-recreate -d" instead of "start"/"restart".
        // Podman rootless reuses the container's network namespace on restart, so DNS resolution
        // is stale from container creation time. Force-recreate tears down and rebuilds the
        // container, giving it a fresh network context and re-evaluating depends_on conditions.
        var podmanForceRecreate = platform == ComposePlatform.Podman
            && request.Action is ComposeAction.Start or ComposeAction.Restart;

        var args = new List<string> { "compose" };
        if (UsesPodmanReplace(platform, request.Action == ComposeAction.Up || podmanForceRecreate, Configuration.CrossposeEnvironment.WslUsesDockerCompose))
        {
            args.Add("--podman-run-args=--replace");
        }
        if (!string.IsNullOrWhiteSpace(projectName))
        {
            args.Add("-p");
            args.Add(Quote(projectName));
        }

        foreach (var file in files)
        {
            args.Add("-f");
            args.Add(Quote(AdaptPathForRunner(runner, file.FullPath)));
        }

        // Dev overrides go last so they merge over their base service.
        foreach (var overlay in devOverlays.FilesFor(platform))
        {
            args.Add("-f");
            args.Add(Quote(AdaptPathForRunner(runner, overlay)));
        }

        var baseArgs = args.ToList();
        if (podmanForceRecreate)
        {
            args.Add("up");
            args.Add("--force-recreate");
            args.Add("-d");
            args.Add("--no-start");
        }
        else
        {
            args.Add(request.Action.ToCommand());
            if (request.Detached && request.Action == ComposeAction.Up)
            {
                args.Add("-d");
                // podman-compose ignores depends_on conditions; the start gate below starts containers once their dependencies are ready.
                if (platform == ComposePlatform.Podman) args.Add("--no-start");
            }
        }

        var extras = request.AdditionalArguments ?? [];
        if (podmanForceRecreate && extras.Count > 0 && extras.All(e => !e.StartsWith('-')))
        {
            var deps = PodmanStartGate.ParseDependencies(files.Select(f => System.IO.File.ReadAllText(f.FullPath)));
            var expanded = PodmanStartGate.WithDependents(extras.ToList(), deps);
            if (expanded.Count > extras.Count)
                _logger.LogInformation("Recreating dependents with the named services: {Dependents}", string.Join(", ", expanded.Skip(extras.Count)));
            extras = expanded;
        }

        foreach (var extra in extras)
        {
            args.Add(extra);
        }

        _logger.LogInformation("Running {Platform} compose: {Command}", platform, string.Join(" ", args));
        var env = await BuildEnvironmentAsync(layout, request.Action == ComposeAction.Up || podmanForceRecreate, cancellationToken).ConfigureAwait(false);
        var devEnv = devOverlays.EnvironmentFor(platform);
        if (devEnv.Count > 0)
        {
            var merged = env is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(env, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in devEnv) merged[key] = value;
            env = merged;
        }

        if (platform == ComposePlatform.Podman && Configuration.CrossposeEnvironment.WslUsesDockerCompose)
        {
            var socket = await PodmanApiSocket.EnsureAsync(_processRunner, cancellationToken).ConfigureAwait(false);
            if (!PodmanApiSocket.ParseProbe(socket.StandardOutput).Up)
                _logger.LogWarning("event=compose.podman.api_socket_failed exit={Exit}", socket.ExitCode);
            if (request.Action == ComposeAction.Up || podmanForceRecreate)
            {
                var synced = await PodmanAuthFiles.SyncDockerConfigAsync(_logger, cancellationToken).ConfigureAwait(false);
                if (synced.Count > 0)
                    _logger.LogInformation("Copied podman sign-ins for {Registries} into Docker's config.json for compose pulls.", string.Join(", ", synced));
            }
        }

        if (request.Action == ComposeAction.Up && !podmanForceRecreate && !request.RecreateInfra && extras.All(e => e.StartsWith('-')))
        {
            var (all, infra) = InfraServices.Parse(files.Select(f => System.IO.File.ReadAllText(f.FullPath)));
            if (infra.Count > 0)
            {
                var ps = await runner.ExecAsync([.. baseArgs, "ps", "--services", "--filter", "status=running"], env, cancellationToken).ConfigureAwait(false);
                var running = ps.IsSuccess
                    ? ps.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
                if (!ps.IsSuccess)
                    _logger.LogWarning("event=compose.infra.running_unknown platform={Platform} exit={Exit} Running infra may be recreated.", platform, ps.ExitCode);
                if (InfraServices.ServicesToUp(all, infra, running) is { } targets)
                {
                    _logger.LogInformation("Leaving running infra as it is (pass --recreate-infra to recreate it): {Infra}", string.Join(", ", running.Where(infra.Contains)));
                    args.Add("--no-deps");
                    args.AddRange(targets);
                }
            }
        }

        // For podman Up: run a concurrent healthcheck driver so containers with
        // service_healthy depends_on conditions can transition out of "starting".
        // crosspose-data has no systemd, so podman's healthcheck timer never fires
        // automatically — without this, compose up blocks until it times out.
        //
        // compose up -d returns immediately (detached). We keep the driver alive for
        // a grace period after compose exits so containers that were still in "created"
        // when compose returned have time to start and become healthy.
        if (platform == ComposePlatform.Podman && (request.Action == ComposeAction.Up || podmanForceRecreate))
        {
            using var hcCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var dependencies = LoadDependencies(files);
            var stopped = request.Action == ComposeAction.Up && !string.IsNullOrWhiteSpace(projectName)
                ? await StoppedPodmanContainersAsync(projectName, dependencies, cancellationToken).ConfigureAwait(false)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loop = await PodmanHealthcheckLoop.EnsureAsync(_processRunner, cancellationToken).ConfigureAwait(false);
            if (!PodmanHealthcheckLoop.ParseState(loop.StandardOutput).Up)
                _logger.LogWarning("event=compose.podman.healthcheck_loop_failed exit={Exit}", loop.ExitCode);
            var composeTask = runner.ExecAsync(args, env, cancellationToken);
            var restartAfter = LoadRestartAfter(files);
            // Recreated rather than restarted: images whose startup rewrites files in place do not start a second time.
            Func<string, Task> recreate = async service =>
            {
                var targets = PodmanStartGate.WithDependents([service], dependencies);
                _logger.LogInformation("Recreating {Service} because a service it restarts after has finished: {Targets}", service, string.Join(", ", targets));
                var result = await runner.ExecAsync([.. baseArgs, "up", "--force-recreate", "--no-deps", "-d", "--no-start", .. targets], env, cancellationToken).ConfigureAwait(false);
                if (!result.IsSuccess)
                    _logger.LogWarning("event=compose.podman.restart_after_failed service={Service} error={Error}", service,
                        string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput.Trim() : result.StandardError.Trim());
            };
            var hcTask = RunPodmanHealthcheckDriverAsync(dependencies, restartAfter, recreate, stopped, composeTask, hcCts.Token);
            var composeResult = await composeTask.ConfigureAwait(false);
            try { await hcTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            return new PlatformCommandResult("podman", composeResult);
        }

        var result = await runner.ExecAsync(args, env, cancellationToken).ConfigureAwait(false);
        return new PlatformCommandResult(platform == ComposePlatform.Docker ? "docker" : "podman", result);
    }

    private static string AdaptPathForRunner(IContainerPlatformRunner runner, string path) =>
        runner.BaseCommand.Equals("wsl", StringComparison.OrdinalIgnoreCase)
            ? WslRunner.ToWslPath(path)
            : path;

    private static string Quote(string value) =>
        value.Contains(' ') ? $"\"{value}\"" : value;

    private async Task<IReadOnlyDictionary<string, string>?> BuildEnvironmentAsync(
        ComposeProjectLayout layout,
        bool createsContainers,
        CancellationToken cancellationToken)
    {
        // Podman start/restart recreate containers, so they need the bridge IPs as much as up does.
        if (!createsContainers)
        {
            return null;
        }

        var network = GetPreferredNetwork(layout.RootPath) ?? TryResolveNetworkFromComposeFiles(layout);
        if (string.IsNullOrWhiteSpace(network))
        {
            return null;
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var gateway = await ResolveNatGatewayAsync(network, layout, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(gateway))
        {
            env["NAT_GATEWAY_IP"] = gateway;
        }

        // Resolve the WSL host IP for Linux→Windows communication.
        var wslHost = await Networking.WslHostResolver.ResolveAsync(_processRunner, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(wslHost))
        {
            env["WSL_HOST_IP"] = wslHost;
        }

        return env.Count > 0 ? env : null;
    }

    private static string? GetPreferredNetwork(string layoutRoot)
    {
        try
        {
            var requirements = PortProxyRequirementLoader.Load(layoutRoot);
            return requirements
                .Select(requirement => requirement.Network)
                .FirstOrDefault(network => !string.IsNullOrWhiteSpace(network));
        }
        catch
        {
            return null;
        }
    }

    private static string? TryResolveNetworkFromComposeFiles(ComposeProjectLayout layout)
    {
        if (layout.WindowsFiles.Count == 0)
        {
            return null;
        }

        var deserializer = new DeserializerBuilder()
            .IgnoreUnmatchedProperties()
            .Build();

        foreach (var file in layout.WindowsFiles)
        {
            if (!File.Exists(file.FullPath)) continue;
            try
            {
                var yaml = File.ReadAllText(file.FullPath);
                var doc = deserializer.Deserialize<Dictionary<object, object>>(yaml);
                if (doc is null) continue;
                if (!doc.TryGetValue("networks", out var networks)) continue;
                var name = TryGetFirstNetworkName(networks);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
            catch
            {
                continue;
            }
        }

        return null;
    }

    private static string? TryGetFirstNetworkName(object? networks)
    {
        if (networks is IDictionary<object, object> dict)
        {
            foreach (var key in dict.Keys)
            {
                if (key is string s && !string.IsNullOrWhiteSpace(s)) return s;
                if (key is not null)
                {
                    var str = key.ToString();
                    if (!string.IsNullOrWhiteSpace(str)) return str;
                }
            }
        }
        else if (networks is IDictionary<string, object?> dict2 && dict2.Count > 0)
        {
            return dict2.Keys.FirstOrDefault();
        }

        return null;
    }

    private async Task<string?> ResolveNatGatewayAsync(string network, ComposeProjectLayout layout, CancellationToken cancellationToken)
    {
        // The Docker nat gateway only serves Windows containers; a Linux-only deployment has none, and Docker may not be installed.
        if (layout.WindowsFiles.Count == 0)
        {
            _logger.LogDebug("event=compose.nat_gateway.skipped reason=no_windows_workloads network={Network}", network);
            return null;
        }

        try
        {
            return await NatGatewayResolver.ResolvePreferredGatewayAddressAsync(_processRunner, cancellationToken, network).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to resolve NAT gateway for network {Network}", network);
            return null;
        }
    }

    /// <summary>
    /// Replaces the literal <c>${NAT_GATEWAY_IP}</c> placeholder in every file under
    /// <c>&lt;sourcePath&gt;/configmaps/</c> with the resolved gateway address.
    /// This is needed because bind-mounted config files are not subject to Docker/podman-compose
    /// environment variable interpolation — only compose file fields are.
    /// </summary>
    private void SubstituteNatGatewayInConfigmaps(string sourcePath, string gatewayIp)
    {
        const string placeholder = "${NAT_GATEWAY_IP}";
        var configmapsDir = System.IO.Path.Combine(sourcePath, "configmaps");
        if (!System.IO.Directory.Exists(configmapsDir)) return;

        foreach (var file in System.IO.Directory.EnumerateFiles(configmapsDir, "*", System.IO.SearchOption.AllDirectories))
        {
            try
            {
                var content = System.IO.File.ReadAllText(file);
                if (!content.Contains(placeholder, System.StringComparison.Ordinal)) continue;
                System.IO.File.WriteAllText(file, content.Replace(placeholder, gatewayIp, System.StringComparison.Ordinal));
                _logger.LogDebug("Substituted NAT_GATEWAY_IP in configmap file {File}", file);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not substitute NAT_GATEWAY_IP in {File}", file);
            }
        }
    }

    /// <summary>
    /// Polls podman for containers whose healthcheck is in "starting" state and calls
    /// `podman healthcheck run` for each. Runs concurrently with `podman-compose up`
    /// to ensure service_healthy depends_on conditions are met without requiring systemd.
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>> LoadDependencies(IReadOnlyList<ComposeFileEntry> files)
    {
        try
        {
            return PodmanStartGate.ParseDependencies(files.Select(f => System.IO.File.ReadAllText(f.FullPath)));
        }
        catch
        {
            return new Dictionary<string, IReadOnlyList<ServiceDependency>>();
        }
    }

    private IReadOnlyDictionary<string, IReadOnlyList<string>> LoadRestartAfter(IReadOnlyList<ComposeFileEntry> files)
    {
        try
        {
            return PodmanStartGate.ParseRestartAfter(files.Select(f => System.IO.File.ReadAllText(f.FullPath)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("event=compose.podman.restart_after_parse_failed error={Error}", ex.Message);
            return new Dictionary<string, IReadOnlyList<string>>();
        }
    }

    private async Task<HashSet<string>> StoppedPodmanContainersAsync(
        string projectName, IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>> dependencies, CancellationToken cancellationToken)
    {
        var result = await new WslRunner(_processRunner).ExecAsync(
            ["-d", Configuration.CrossposeEnvironment.WslDistro, "--", "podman", "ps", "-a", "--format", "json"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            _logger.LogWarning("event=compose.podman.stopped_list_failed project={Project} error={Error}", projectName, result.StandardError.Trim());
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        return new HashSet<string>(PodmanStartGate.StoppedInProject(PodmanStartGate.ParseContainers(result.StandardOutput), projectName, dependencies), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>--podman-run-args is podman-compose's; Docker Compose as podman's provider rejects it and replaces containers itself.</summary>
    public static bool UsesPodmanReplace(ComposePlatform platform, bool upOrRecreate, bool dockerComposeProvider) =>
        platform == ComposePlatform.Podman && upOrRecreate && !dockerComposeProvider;

    private static readonly TimeSpan PodmanDriverIdleTimeout = TimeSpan.FromMinutes(15);

    private async Task RunPodmanHealthcheckDriverAsync(
        IReadOnlyDictionary<string, IReadOnlyList<ServiceDependency>> dependencies,
        IReadOnlyDictionary<string, IReadOnlyList<string>> restartAfter,
        Func<string, Task> recreate,
        HashSet<string> stoppedToStart,
        Task composeTask,
        CancellationToken cancellationToken)
    {
        var wsl = new WslRunner(_processRunner);
        var distro = Configuration.CrossposeEnvironment.WslDistro;
        var lastProgress = DateTime.UtcNow;
        var lastStates = string.Empty;
        var triggersSeenUnfinished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restarted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var awaitingRestart = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

                // podman-compose 1.x creates all containers before starting any, and evaluates
                // service_healthy before starting even the dependency — deadlocking with itself.
                // Work around this by starting any Created containers so they can actually run
                // and have their healthchecks executed.
                var allResult = await wsl.ExecAsync(
                    ["-d", distro, "--", "podman", "ps", "-a", "--format", "json"],
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                var anyCreated = false;
                if (allResult.IsSuccess)
                {
                    var containers = PodmanStartGate.ParseContainers(allResult.StandardOutput);
                    var states = string.Join(';', containers.Select(c => $"{c.Name}={c.State}{HealthOf(c.Status)}").Order(StringComparer.Ordinal));
                    if (states != lastStates) { lastStates = states; lastProgress = DateTime.UtcNow; }
                    foreach (var created in containers.Where(c => c.State is "created" or "configured"
                                 || (c.State is "exited" or "stopped" && stoppedToStart.Contains(c.Name))))
                    {
                        anyCreated = true;
                        if (PodmanStartGate.IsRecreateTemporary(created.Name)) continue;
                        if (!PodmanStartGate.CanStart(created.Service, dependencies, containers)) continue;

                        stoppedToStart.Remove(created.Name);
                        _logger.LogInformation("Starting {State} podman container {Container}", created.State, created.Name);
                        var startResult = await wsl.ExecAsync(
                            ["-d", distro, "--", "podman", "start", created.Name],
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        if (!startResult.IsSuccess)
                        {
                            _logger.LogWarning("Failed to start container {Container}: {Error}",
                                created.Name,
                                string.IsNullOrWhiteSpace(startResult.StandardError)
                                    ? startResult.StandardOutput
                                    : startResult.StandardError);
                        }
                    }

                    foreach (var service in PodmanStartGate.DueRestarts(restartAfter, containers, triggersSeenUnfinished, restarted))
                    {
                        restarted.Add(service);
                        await recreate(service).ConfigureAwait(false);
                        anyCreated = true;
                    }
                    awaitingRestart = PodmanStartGate.AwaitingRestartTrigger(restartAfter, containers, restarted);
                }

                // Run healthchecks for any running containers still in "starting" state.
                var startingResult = await wsl.ExecAsync(
                    ["-d", distro, "--", "podman", "ps", "--filter", "health=starting", "--format", "{{.Names}}"],
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (startingResult.IsSuccess)
                {
                    var due = await PodmanHealthcheckDue.FilterAsync(_processRunner, SplitNames(startingResult.StandardOutput).ToList(), _logger, cancellationToken).ConfigureAwait(false);
                    foreach (var name in due)
                    {
                        _logger.LogDebug("Driving healthcheck for {Container}", name);
                        await wsl.ExecAsync(
                            ["-d", distro, "--", "podman", "healthcheck", "run", name],
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                }

                if (composeTask.IsCompleted && !anyCreated && !awaitingRestart) break;
                // Waiting containers keep the driver alive while their dependencies still change state (long migrations).
                if (composeTask.IsCompleted && DateTime.UtcNow - lastProgress > PodmanDriverIdleTimeout)
                {
                    _logger.LogWarning("event=compose.podman.driver_idle_timeout minutes={Minutes} Created containers still wait on dependencies that stopped changing state", PodmanDriverIdleTimeout.TotalMinutes);
                    break;
                }
            }
            catch (OperationCanceledException) { break; }
            catch { /* best effort — don't interrupt compose up */ }
        }
    }

    private static string HealthOf(string status) =>
        status.Contains("(healthy)", StringComparison.OrdinalIgnoreCase) ? "+healthy"
        : status.Contains("(unhealthy)", StringComparison.OrdinalIgnoreCase) ? "+unhealthy" : string.Empty;

    private static IEnumerable<string> SplitNames(string output) =>
        output.Split(['\r', '\n'], System.StringSplitOptions.RemoveEmptyEntries | System.StringSplitOptions.TrimEntries)
              .Where(n => !string.IsNullOrWhiteSpace(n));

    /// <summary>
    /// Removes Docker networks that match the Dekompose naming convention (*_dekompose-*)
    /// and have no attached containers. Called before compose up to prevent HNS 0x32 errors
    /// caused by stale NAT networks accumulating from previous deployments.
    /// </summary>
    private async Task PruneOrphanedDekomposNetworksAsync(CancellationToken cancellationToken)
    {
        const string pattern = "_dekompose-";
        try
        {
            // ExecAsync joins args with spaces; quote tokens that contain spaces so Windows
            // argument parsing passes them as a single token to docker.
            var lsResult = await _dockerRunner.ExecAsync(
                new[] { "network", "ls", "--format", "{{.Name}}" },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!lsResult.IsSuccess || string.IsNullOrWhiteSpace(lsResult.StandardOutput))
            {
                return;
            }

            var candidates = lsResult.StandardOutput
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(n => n.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var name in candidates)
            {
                // "{{len .Containers}}" contains a space — wrap in quotes so it reaches docker as one argument.
                var inspectResult = await _dockerRunner.ExecAsync(
                    new[] { "network", "inspect", "--format", "\"{{len .Containers}}\"", name },
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (!inspectResult.IsSuccess) continue;

                if (int.TryParse(inspectResult.StandardOutput.Trim(), out var count) && count == 0)
                {
                    _logger.LogInformation("Removing orphaned Dekompose Docker network {Network}", name);
                    await _dockerRunner.ExecAsync(
                        new[] { "network", "rm", name },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            // Best-effort — don't block compose up if cleanup fails
            _logger.LogWarning(ex, "Failed to prune orphaned Dekompose Docker networks");
        }
    }
}
