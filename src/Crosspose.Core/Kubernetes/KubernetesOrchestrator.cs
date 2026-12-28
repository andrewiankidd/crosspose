using System.Text;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Kubernetes;

public sealed record KubernetesStepResult(bool Succeeded, string Output);

/// <summary>
/// Installs a Kubernetes bundle on the local minikube cluster: controllers and placeholder CRDs first, then the cluster
/// objects dekompose wrote (infra, secrets, alias Services), then the chart with helm, then forwards for host names.
/// </summary>
public sealed class KubernetesOrchestrator
{
    private const string HostNamesBegin = "# crosspose host-names begin";
    private const string HostNamesEnd = "# crosspose host-names end";

    private readonly ProcessRunner _runner;
    private readonly ILogger _logger;
    private readonly Func<string, string?> _environment;

    public KubernetesOrchestrator(ProcessRunner runner, ILogger logger, Func<string, string?>? environment = null)
    {
        _runner = runner;
        _logger = logger;
        _environment = environment ?? Environment.GetEnvironmentVariable;
    }

    public async Task<KubernetesStepResult> UpAsync(string bundleDirectory, CancellationToken cancellationToken = default)
    {
        var bundle = KubernetesBundle.Load(bundleDirectory);
        var root = Path.Combine(bundleDirectory, KubernetesBundle.Folder);
        var output = new StringBuilder();

        var steps = new (string Name, Func<Task<KubernetesStepResult>> Run)[]
        {
            ("cluster", () => EnsureClusterAsync(cancellationToken)),
            ("node-limits", () => Step("node-limits", KubernetesTarget.NodeLimitsScript, cancellationToken)),
            ("registry", () => Step("registry", RegistryScript(bundle.Namespace), cancellationToken)),
            ("controllers", () => Step("controllers", ControllersScript(bundle), cancellationToken)),
            ("kinds", () => Step("kinds", KindsScript(bundle), cancellationToken)),
            ("builds", () => Step("builds", BuildsScript(bundle, root), cancellationToken)),
            ("cluster-objects", () => Step("cluster-objects", ClusterObjectsScript(bundle, root), cancellationToken)),
            ("host-names", () => ApplyHostNamesAsync(bundle, cancellationToken)),
            ("node-labels", () => Step("node-labels", NodeLabelsScript(bundle), cancellationToken)),
            ("helm", () => Step("helm", HelmScript(bundle, root), cancellationToken)),
            ("service-accounts", () => Step("service-accounts", ServiceAccountsScript(bundle.Namespace), cancellationToken)),
            ("forwards", () => Step("forwards", ForwardsScript(bundle), cancellationToken)),
            ("jobs", () => RerunFailedJobsAsync(bundle, root, cancellationToken)),
        };

        foreach (var (name, run) in steps)
        {
            _logger.LogInformation("Kubernetes up: {Step}", name);
            var result = await run().ConfigureAwait(false);
            output.AppendLine(result.Output.TrimEnd());
            if (!result.Succeeded)
                return new KubernetesStepResult(false, output.ToString());
        }

        var pods = await KubernetesTarget.RunAsync(_runner, $"export PATH=\"/usr/local/bin:$PATH\"\nkubectl -n {KubernetesTarget.Quote(bundle.Namespace)} get pods\n", cancellationToken).ConfigureAwait(false);
        output.AppendLine(pods.StandardOutput.TrimEnd());
        return new KubernetesStepResult(true, output.ToString());
    }

    /// <summary>The bundle's pods in its namespace; empty when the cluster cannot be reached (logged).</summary>
    public async Task<IReadOnlyList<KubernetesPodStatus>> PodsAsync(string bundleDirectory, CancellationToken cancellationToken = default)
    {
        var bundle = KubernetesBundle.Load(bundleDirectory);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(WslProbe.DefaultTimeout);
        Crosspose.Core.Diagnostics.ProcessResult result;
        try
        {
            result = await KubernetesTarget.RunAsync(_runner, PodsScript(bundle, Path.Combine(bundleDirectory, KubernetesBundle.Folder)), limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("event=kubernetes.pods_timeout timeout={Timeout} The distro did not answer; Doctor's crosspose-wsl-instance check reports a hung distro.", WslProbe.DefaultTimeout);
            return [];
        }
        if (!result.IsSuccess)
        {
            _logger.LogWarning("event=kubernetes.pods_failed exit={Exit} error={Error}", result.ExitCode, result.StandardError.Trim());
            return [];
        }
        try
        {
            var parts = result.StandardOutput.Split(PodsMarker, 2);
            if (parts.Length < 2) return KubernetesPodStatus.Parse(parts[0]);
            return KubernetesPodStatus.Parse(parts[1], KubernetesPodStatus.ParseSelectors(parts[0]));
        }
        catch (System.Text.Json.JsonException ex)
        {
            _logger.LogWarning(ex, "event=kubernetes.pods_unreadable");
            return [];
        }
    }

    /// <summary>Waits for the namespace's Deployments and Rollouts, then creates the release's failed Jobs again, once.</summary>
    private async Task<KubernetesStepResult> RerunFailedJobsAsync(KubernetesBundle bundle, string root, CancellationToken cancellationToken)
    {
        var ns = KubernetesTarget.Quote(bundle.Namespace);
        var list = await KubernetesTarget.RunAsync(_runner, $"export PATH=\"/usr/local/bin:$PATH\"\nkubectl -n {ns} get jobs -o json\n", cancellationToken).ConfigureAwait(false);
        if (!list.IsSuccess)
        {
            _logger.LogWarning("event=kubernetes.jobs.list_failed exit={Exit} error={Error}", list.ExitCode, list.StandardError.Trim());
            return new KubernetesStepResult(true, string.Empty);
        }
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> failed;
        try
        {
            failed = KubernetesJobs.FailedReleaseJobs(list.StandardOutput, bundle.Release);
        }
        catch (System.Text.Json.JsonException ex)
        {
            _logger.LogWarning(ex, "event=kubernetes.jobs.unreadable");
            return new KubernetesStepResult(true, string.Empty);
        }
        if (failed.Count == 0) return new KubernetesStepResult(true, "No failed Jobs");

        var names = failed.Select(j => (string?)j["metadata"]?["name"] ?? string.Empty).ToList();
        _logger.LogInformation("Jobs {Jobs} failed; waiting for the workloads to be ready (up to {Minutes} minutes) to run them again.", string.Join(", ", names), JobRerunWait.TotalMinutes);
        var dir = Path.Combine(root, ".run", "jobs");
        Directory.CreateDirectory(dir);
        var script = new StringBuilder("export PATH=\"/usr/local/bin:$PATH\"\n");
        var seconds = (int)JobRerunWait.TotalSeconds;
        script.AppendLine($"kubectl -n {ns} wait --for=condition=Available deployment --all --timeout={seconds}s >/dev/null 2>&1 || echo 'event=kubernetes.jobs.workloads_not_ready kind=Deployment'");
        script.AppendLine($"END=$(( $(date +%s) + {seconds} ))");
        script.AppendLine($"while [ $(date +%s) -lt $END ]; do N=$(kubectl -n {ns} get rollouts.argoproj.io -o jsonpath='{{range .items[*]}}{{.status.phase}}{{\"\\n\"}}{{end}}' 2>/dev/null | grep -v -c '^Healthy$'); [ \"$N\" = 0 ] && break; sleep 10; done");
        foreach (var job in failed)
        {
            var name = (string?)job["metadata"]?["name"] ?? string.Empty;
            var file = Path.Combine(dir, name + ".json");
            File.WriteAllText(file, KubernetesJobs.Rerunnable(job).ToJsonString());
            script.AppendLine($"kubectl -n {ns} delete job {KubernetesTarget.Quote(name)} --cascade=foreground --wait >/dev/null && kubectl -n {ns} create -f {KubernetesTarget.Quote(WslRunner.ToWslPath(file))} >/dev/null && echo 'event=kubernetes.jobs.rerun job={name} Created again after the workloads were ready'");
        }
        var result = await Step("jobs", script.ToString(), cancellationToken).ConfigureAwait(false);
        foreach (var line in result.Output.Split('\n').Where(l => l.Contains("event=kubernetes.jobs.", StringComparison.Ordinal)))
            _logger.LogInformation("{Line}", line.Trim());
        return result;
    }

    internal static readonly TimeSpan JobRerunWait = TimeSpan.FromMinutes(30);

    internal const string PodsMarker = "@@crosspose-pods@@";

    /// <summary>The release's and the bundle's own workloads (for their selectors), then the namespace's pods: the namespace is shared with other bundles.</summary>
    internal static string PodsScript(KubernetesBundle bundle, string root)
    {
        var ns = KubernetesTarget.Quote(bundle.Namespace);
        var script = new StringBuilder("export PATH=\"/usr/local/bin:$PATH\"\n");
        script.AppendLine($"W=$({ManifestSources(bundle, root)} | kubectl get -n {ns} --ignore-not-found -o json -f - 2>/dev/null)");
        script.AppendLine("[ -n \"$W\" ] || W='{\"items\":[]}'");
        script.AppendLine("printf '%s\\n' \"$W\"");
        script.AppendLine($"echo '{PodsMarker}'");
        script.AppendLine($"kubectl -n {ns} get pods -o json");
        return script.ToString();
    }

    /// <summary>The release's manifest and hooks and the bundle's cluster files, as one YAML stream.</summary>
    private static string ManifestSources(KubernetesBundle bundle, string root)
    {
        var ns = KubernetesTarget.Quote(bundle.Namespace);
        var rel = KubernetesTarget.Quote(bundle.Release);
        var sources = new StringBuilder($"{{ helm get manifest {rel} -n {ns} 2>/dev/null; echo; echo '---'; helm get hooks {rel} -n {ns} 2>/dev/null");
        foreach (var file in bundle.Persistent.Concat(bundle.Cluster))
        {
            var run = Interpolated(root, file);
            var path = File.Exists(run) ? run : Path.Combine(root, file);
            sources.Append($"; echo; echo '---'; cat {KubernetesTarget.Quote(WslRunner.ToWslPath(path))}");
        }
        return sources.Append("; }").ToString();
    }

    internal const string ReplicasAnnotation = "crosspose.io/replicas";

    /// <summary>
    /// Stop scales the project's Deployments, StatefulSets and Rollouts to 0 (their counts kept in an annotation) and waits
    /// for their pods to go, so a volume is free before the next start. Start scales them back; Restart replaces their pods.
    /// </summary>
    internal static string WorkloadActionScript(KubernetesBundle bundle, string root, ComposeAction action)
    {
        var ns = KubernetesTarget.Quote(bundle.Namespace);
        var script = new StringBuilder("export PATH=\"/usr/local/bin:$PATH\"\nF=0\nN=0\n");
        script.AppendLine($"WL=$({ManifestSources(bundle, root)} | kubectl get -n {ns} --ignore-not-found -o name -f - 2>/dev/null | grep -E '^(deployment\\.apps|statefulset\\.apps|rollout\\.argoproj\\.io)/' | sort -u)");
        script.AppendLine("[ -n \"$WL\" ] || { echo 'No workloads of this project are in the cluster.'; exit 0; }");
        switch (action)
        {
            case ComposeAction.Stop:
                script.AppendLine($$$"""
                    for o in $WL; do
                      r=$(kubectl -n {{{ns}}} get $o -o jsonpath='{.spec.replicas}'); r=${r:-1}
                      [ "$r" = 0 ] && continue
                      kubectl -n {{{ns}}} annotate $o {{{ReplicasAnnotation}}}=$r --overwrite >/dev/null && kubectl -n {{{ns}}} scale $o --replicas=0 >/dev/null && echo "Stopped $o (was $r)" && N=$((N+1)) || { F=$((F+1)); echo "event=kubernetes.stop.failed workload=$o" >&2; }
                    done
                    [ "$N" -gt 0 ] || echo 'Every workload was already stopped.'
                    END=$(( $(date +%s) + 300 ))
                    for o in $WL; do
                      SEL=$(kubectl -n {{{ns}}} get $o -o go-template='{{range $k, $v := .spec.selector.matchLabels}}{{$k}}={{$v}},{{end}}'); SEL=${SEL%,}
                      [ -n "$SEL" ] || continue
                      while [ -n "$(kubectl -n {{{ns}}} get pods -l "$SEL" -o name 2>/dev/null)" ]; do
                        [ $(date +%s) -lt $END ] || { F=$((F+1)); echo "event=kubernetes.stop.timeout workload=$o Pods still running after 5 minutes" >&2; break; }
                        sleep 3
                      done
                    done
                    """);
                break;
            case ComposeAction.Start:
                script.AppendLine($$$"""
                    for o in $WL; do
                      r=$(kubectl -n {{{ns}}} get $o -o jsonpath='{.spec.replicas}')
                      [ "$r" = 0 ] || continue
                      want=$(kubectl -n {{{ns}}} get $o -o go-template='{{index .metadata.annotations "{{{ReplicasAnnotation}}}"}}' 2>/dev/null)
                      case "$want" in ''|*[!0-9]*) want=1;; esac
                      kubectl -n {{{ns}}} scale $o --replicas=$want >/dev/null && kubectl -n {{{ns}}} annotate $o {{{ReplicasAnnotation}}}- >/dev/null && echo "Started $o ($want)" && N=$((N+1)) || { F=$((F+1)); echo "event=kubernetes.start.failed workload=$o" >&2; }
                    done
                    [ "$N" -gt 0 ] || echo 'Every workload was already running.'
                    """);
                break;
            case ComposeAction.Restart:
                script.AppendLine($$$"""
                    for o in $WL; do
                      case $o in
                        rollout.argoproj.io/*) kubectl -n {{{ns}}} patch $o --type merge -p "{\"spec\":{\"restartAt\":\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\"}}" >/dev/null ;;
                        *) kubectl -n {{{ns}}} rollout restart $o >/dev/null ;;
                      esac && echo "Restarted $o" || { F=$((F+1)); echo "event=kubernetes.restart.failed workload=$o" >&2; }
                    done
                    """);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, $"'{action.ToCommand()}' is not a workload action.");
        }
        script.AppendLine("[ \"$F\" = 0 ]");
        return script.ToString();
    }

    public Task<KubernetesStepResult> StopAsync(string bundleDirectory, CancellationToken cancellationToken = default) =>
        WorkloadActionAsync(bundleDirectory, ComposeAction.Stop, cancellationToken);

    public Task<KubernetesStepResult> StartAsync(string bundleDirectory, CancellationToken cancellationToken = default) =>
        WorkloadActionAsync(bundleDirectory, ComposeAction.Start, cancellationToken);

    public Task<KubernetesStepResult> RestartAsync(string bundleDirectory, CancellationToken cancellationToken = default) =>
        WorkloadActionAsync(bundleDirectory, ComposeAction.Restart, cancellationToken);

    private async Task<KubernetesStepResult> WorkloadActionAsync(string bundleDirectory, ComposeAction action, CancellationToken cancellationToken)
    {
        var bundle = KubernetesBundle.Load(bundleDirectory);
        var root = Path.Combine(bundleDirectory, KubernetesBundle.Folder);
        if (action == ComposeAction.Stop)
        {
            var status = await KubernetesTarget.RunAsync(_runner, KubernetesTarget.StatusScript, cancellationToken).ConfigureAwait(false);
            if (!KubernetesTarget.IsRunning(status.StandardOutput))
            {
                _logger.LogInformation("event=kubernetes.stop.cluster_not_running profile={Profile} Nothing is running to stop.", KubernetesTarget.Profile);
                return new KubernetesStepResult(true, $"minikube {KubernetesTarget.Profile} is not running; nothing to stop.");
            }
        }
        else
        {
            var cluster = await EnsureClusterAsync(cancellationToken).ConfigureAwait(false);
            if (!cluster.Succeeded) return cluster;
        }

        var script = action == ComposeAction.Stop
            ? "export PATH=\"/usr/local/bin:$PATH\"\n" + StopForwards(bundle) + WorkloadActionScript(bundle, root, action)
            : WorkloadActionScript(bundle, root, action);
        var result = await Step(action.ToCommand(), script, cancellationToken).ConfigureAwait(false);
        if (action != ComposeAction.Start || !result.Succeeded) return result;
        var forwards = await Step("forwards", ForwardsScript(bundle), cancellationToken).ConfigureAwait(false);
        return new KubernetesStepResult(forwards.Succeeded, (result.Output + "\n" + forwards.Output).Trim());
    }

    /// <summary>The last lines a pod logged (all its containers).</summary>
    public async Task<string> LogsAsync(string bundleDirectory, string pod, int tail = 300, CancellationToken cancellationToken = default)
    {
        var bundle = KubernetesBundle.Load(bundleDirectory);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(WslProbe.DefaultTimeout);
        Crosspose.Core.Diagnostics.ProcessResult result;
        try
        {
            result = await KubernetesTarget.RunAsync(_runner, $"export PATH=\"/usr/local/bin:$PATH\"\nkubectl -n {KubernetesTarget.Quote(bundle.Namespace)} logs {KubernetesTarget.Quote(pod)} --all-containers --tail={tail} 2>&1\n", limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("event=kubernetes.logs_timeout pod={Pod} timeout={Timeout}", pod, WslProbe.DefaultTimeout);
            return $"No answer from the distro within {WslProbe.DefaultTimeout.TotalSeconds:0} s. Run Doctor: crosspose-wsl-instance reports a hung distro.";
        }
        if (!result.IsSuccess) _logger.LogWarning("event=kubernetes.logs_failed pod={Pod} exit={Exit}", pod, result.ExitCode);
        return result.StandardOutput;
    }

    public async Task<KubernetesStepResult> DownAsync(string bundleDirectory, CancellationToken cancellationToken = default)
    {
        var bundle = KubernetesBundle.Load(bundleDirectory);
        var cluster = await EnsureClusterAsync(cancellationToken).ConfigureAwait(false);
        if (!cluster.Succeeded)
        {
            _logger.LogError("event=kubernetes.down.cluster_unavailable profile={Profile} Nothing was removed.", KubernetesTarget.Profile);
            return cluster;
        }
        var root = Path.Combine(bundleDirectory, KubernetesBundle.Folder);
        var ns = KubernetesTarget.Quote(bundle.Namespace);
        var script = new StringBuilder("export PATH=\"/usr/local/bin:$PATH\"\n");
        script.AppendLine(StopForwards(bundle));
        script.AppendLine($"helm uninstall {KubernetesTarget.Quote(bundle.Release)} -n {ns} --wait --timeout 5m || true");
        foreach (var file in bundle.Cluster)
            script.AppendLine($"kubectl delete -n {ns} --ignore-not-found --cascade=foreground --wait -f {KubernetesTarget.Quote(WslRunner.ToWslPath(Interpolated(root, file)))} || true");
        return await Step("down", script.ToString(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<KubernetesStepResult> EnsureClusterAsync(CancellationToken cancellationToken)
    {
        var status = await KubernetesTarget.RunAsync(_runner, KubernetesTarget.StatusScript, cancellationToken).ConfigureAwait(false);
        if (KubernetesTarget.IsRunning(status.StandardOutput))
            return await Step("cluster", $"export PATH=\"/usr/local/bin:$PATH\"\nkubectl config use-context {KubernetesTarget.Profile} >/dev/null && echo 'minikube {KubernetesTarget.Profile} is running'\n", cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Starting minikube profile {Profile} ({State}); a first start pulls its base image.", KubernetesTarget.Profile, status.StandardOutput.Trim());
        return await Step("cluster", KubernetesTarget.StartScript, cancellationToken).ConfigureAwait(false);
    }

    private async Task<KubernetesStepResult> Step(string name, string script, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(script)) return new KubernetesStepResult(true, string.Empty);
        var result = await KubernetesTarget.RunAsync(_runner, script, cancellationToken).ConfigureAwait(false);
        var text = (result.StandardOutput + "\n" + result.StandardError).Trim();
        if (!result.IsSuccess)
            _logger.LogError("event=kubernetes.up.step_failed step={Step} exit={Exit} error={Error}", name, result.ExitCode, Tail(text));
        return new KubernetesStepResult(result.IsSuccess, text);
    }

    internal static string RegistryScript(string ns)
    {
        var q = KubernetesTarget.Quote(ns);
        var secret = KubernetesTarget.RegistrySecret;
        // Podman's sign-ins (refreshed by Doctor and by compose up) become the namespace's pull secret.
        return $$"""
            set -e
            export PATH="/usr/local/bin:$PATH"
            kubectl create namespace {{q}} --dry-run=client -o yaml | kubectl apply -f - >/dev/null
            AUTH="${REGISTRY_AUTH_FILE:-${XDG_RUNTIME_DIR:-/run/user/0}/containers/auth.json}"
            [ -s "$AUTH" ] || AUTH="$HOME/.config/containers/auth.json"
            [ -s "$AUTH" ] || AUTH="$HOME/.docker/config.json"
            if [ -s "$AUTH" ]; then
              kubectl -n {{q}} create secret generic {{secret}} --type=kubernetes.io/dockerconfigjson --from-file=.dockerconfigjson="$AUTH" --dry-run=client -o yaml | kubectl apply -f - >/dev/null
              kubectl -n {{q}} patch serviceaccount default -p '{"imagePullSecrets":[{"name":"{{secret}}"}]}' >/dev/null
              echo "Registry sign-ins from $AUTH copied to secret {{secret}}"
            else
              echo "event=kubernetes.registry.no_auth No podman sign-ins found; private images will not pull. Run Doctor with --fix." >&2
            fi
            """;
    }

    internal static string ControllersScript(KubernetesBundle bundle)
    {
        if (bundle.Controllers.Count == 0) return string.Empty;
        var script = new StringBuilder("set -e\nexport PATH=\"/usr/local/bin:$PATH\"\n");
        foreach (var c in bundle.Controllers)
        {
            var ns = KubernetesTarget.Quote(string.IsNullOrWhiteSpace(c.Namespace) ? c.Name : c.Namespace);
            script.AppendLine($"kubectl create namespace {ns} --dry-run=client -o yaml | kubectl apply -f - >/dev/null");
            script.AppendLine($"kubectl apply --server-side --force-conflicts -n {ns} -f {KubernetesTarget.Quote(c.Manifest)} >/dev/null");
            script.AppendLine($"kubectl -n {ns} rollout status deployment --timeout=300s");
            script.AppendLine($"echo 'Controller {c.Name} ready'");
        }
        script.AppendLine("kubectl wait --for=condition=Established crd --all --timeout=120s >/dev/null");
        return script.ToString();
    }

    internal static string KindsScript(KubernetesBundle bundle)
    {
        if (bundle.Kinds.Count == 0) return string.Empty;
        var script = new StringBuilder("set -e\nexport PATH=\"/usr/local/bin:$PATH\"\n");
        foreach (var kind in bundle.Kinds)
        {
            // A kind the cluster serves (from a controller or earlier install) is left alone.
            script.AppendLine($"if ! kubectl api-resources --api-group={KubernetesTarget.Quote(kind.Group)} -o name 2>/dev/null | grep -qx {KubernetesTarget.Quote($"{kind.Plural}.{kind.Group}")}; then");
            script.AppendLine("cat <<'CROSSPOSE_CRD' | kubectl apply -f - >/dev/null");
            script.AppendLine(kind.PlaceholderCrd());
            script.AppendLine("CROSSPOSE_CRD");
            script.AppendLine($"echo 'Placeholder CRD for {kind.Kind} ({kind.ApiVersion}); nothing acts on these objects'");
            script.AppendLine("fi");
        }
        script.AppendLine("kubectl wait --for=condition=Established crd --all --timeout=120s >/dev/null");
        return script.ToString();
    }

    internal static string BuildsScript(KubernetesBundle bundle, string root)
    {
        if (bundle.Builds.Count == 0) return string.Empty;
        var script = new StringBuilder("set -e\nexport PATH=\"/usr/local/bin:$PATH\"\n");
        foreach (var build in bundle.Builds)
        {
            var image = KubernetesTarget.Quote(build.Image);
            var context = KubernetesTarget.Quote(WslRunner.ToWslPath(Path.Combine(root, build.Context)));
            script.AppendLine($"if minikube -p {KubernetesTarget.Profile} image ls 2>/dev/null | grep -q {KubernetesTarget.Quote(build.Image.Split(':')[0])}; then echo 'Image {build.Image} already built'; else");
            script.AppendLine($"  minikube -p {KubernetesTarget.Profile} image build -t {image} {context}");
            // The image is in containerd now; the build cache would otherwise keep a second copy of every layer.
            script.AppendLine($"  minikube -p {KubernetesTarget.Profile} ssh -- sudo buildctl prune --all >/dev/null || true");
            script.AppendLine("fi");
        }
        return script.ToString();
    }

    private string ClusterObjectsScript(KubernetesBundle bundle, string root)
    {
        var script = new StringBuilder("set -e\nexport PATH=\"/usr/local/bin:$PATH\"\n");
        foreach (var file in bundle.Persistent.Concat(bundle.Cluster))
        {
            WriteInterpolated(root, file);
            if (IsEmptyList(Interpolated(root, file))) continue;
            script.AppendLine($"kubectl apply -n {KubernetesTarget.Quote(bundle.Namespace)} -f {KubernetesTarget.Quote(WslRunner.ToWslPath(Interpolated(root, file)))}");
        }
        return script.ToString();
    }

    /// <summary>kubectl apply refuses a List without items, which a bundle without secrets, infra or aliases has.</summary>
    internal static bool IsEmptyList(string path)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("items", out var items)
                && items.ValueKind == System.Text.Json.JsonValueKind.Array
                && items.GetArrayLength() == 0;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string HelmScript(KubernetesBundle bundle, string root)
    {
        var args = new StringBuilder();
        foreach (var values in bundle.Values)
        {
            WriteInterpolated(root, values);
            args.Append(" -f ").Append(KubernetesTarget.Quote(WslRunner.ToWslPath(Interpolated(root, values))));
        }
        foreach (var set in bundle.Set)
            args.Append(" --set ").Append(KubernetesTarget.Quote(KubernetesBundle.Interpolate(set, _environment)));
        var plugin = string.Empty;
        if (bundle.UrlRewrites.Count > 0)
        {
            var rewrites = Interpolated(root, "url-rewrites.tsv");
            Directory.CreateDirectory(Path.GetDirectoryName(rewrites)!);
            File.WriteAllText(rewrites, UrlRewritesTsv(bundle));
            plugin = KubernetesTarget.UrlRewritePluginScript + "\n";
            args.Append(" --post-renderer ").Append(KubernetesTarget.UrlRewritePlugin)
                .Append(" --post-renderer-args ").Append(KubernetesTarget.Quote(WslRunner.ToWslPath(rewrites)));
        }
        var chart = KubernetesTarget.Quote(WslRunner.ToWslPath(Path.Combine(root, bundle.Chart)));
        var release = KubernetesTarget.Quote(bundle.Release);
        var ns = KubernetesTarget.Quote(bundle.Namespace);
        // A first install that failed leaves a release helm will not upgrade; it is removed and installed again.
        // Client-side apply, as Argo CD uses: rendered fields set to null fail CRD validation under server-side apply.
        return $"""
            set -e
            export PATH="/usr/local/bin:$PATH"
            {plugin}if helm -n {ns} history {release} -o json >/dev/null 2>&1 && ! helm -n {ns} history {release} -o json | grep -q '"status":"deployed"'; then
              helm -n {ns} uninstall {release} --wait --timeout 5m >/dev/null
              echo 'Removed release {bundle.Release}, which has no deployed revision'
            fi
            if ! OUT=$(helm upgrade --install {release} {chart} -n {ns}{args} --server-side=false --timeout 10m 2>&1); then
              echo "$OUT"
              JOBS=$(printf '%s\n' "$OUT" | grep -o 'cannot patch "[^"]*" with kind Job' | cut -d'"' -f2 | sort -u)
              [ -n "$JOBS" ] || exit 1
              for J in $JOBS; do
                kubectl -n {ns} delete job "$J" --cascade=foreground --wait >/dev/null
                echo "event=kubernetes.helm.job_replaced job=$J A Job's pod template cannot change in place; deleted it so the upgrade creates it again"
              done
              helm upgrade --install {release} {chart} -n {ns}{args} --server-side=false --timeout 10m
            else
              echo "$OUT"
            fi
            """;
    }

    /// <summary>
    /// One rewrite per line, from and to separated by a tab, longest from first so a prefix never shadows a longer one.
    /// Env-limited rewrites follow, with the env names as a third column, so they see the already rewritten values.
    /// </summary>
    internal static string UrlRewritesTsv(KubernetesBundle bundle)
    {
        var valid = bundle.UrlRewrites.Where(r => r.From.Length > 0 && !r.From.Contains('\t') && !r.To.Contains('\t')).ToList();
        return string.Concat(valid.Where(r => r.Env.Count == 0).OrderByDescending(r => r.From.Length).Select(r => $"{r.From}\t{r.To}\n"))
            + string.Concat(valid.Where(r => r.Env.Count > 0).Select(r => $"{r.From}\t{r.To}\t{string.Join(',', r.Env)}\n"));
    }

    internal static string NodeLabelsScript(KubernetesBundle bundle)
    {
        if (bundle.NodeLabels.Count == 0) return string.Empty;
        var labels = string.Join(' ', bundle.NodeLabels.Select(kv => KubernetesTarget.Quote($"{kv.Key}={kv.Value}")));
        return $"set -e\nexport PATH=\"/usr/local/bin:$PATH\"\nkubectl label nodes --all --overwrite {labels} >/dev/null\necho 'Node labelled {string.Join(", ", bundle.NodeLabels.Select(kv => $"{kv.Key}={kv.Value}"))} for the chart node selectors'\n";
    }

    internal static string ServiceAccountsScript(string ns)
    {
        var q = KubernetesTarget.Quote(ns);
        var secret = KubernetesTarget.RegistrySecret;
        // Pods take pull secrets from their ServiceAccount when created, so pods of an account the chart just made are recreated.
        return $$"""
            export PATH="/usr/local/bin:$PATH"
            kubectl -n {{q}} get secret {{secret}} >/dev/null 2>&1 || exit 0
            for sa in $(kubectl -n {{q}} get serviceaccounts -o jsonpath='{.items[*].metadata.name}'); do
              if ! kubectl -n {{q}} get serviceaccount "$sa" -o jsonpath='{.imagePullSecrets[*].name}' | grep -qw {{secret}}; then
                kubectl -n {{q}} patch serviceaccount "$sa" --type=json -p '[{"op":"add","path":"/imagePullSecrets","value":[{"name":"{{secret}}"}]}]' >/dev/null
                kubectl -n {{q}} delete pods --field-selector "spec.serviceAccountName=$sa" --wait=false >/dev/null 2>&1 || true
                echo "Pull secret added to service account $sa"
              fi
            done
            exit 0
            """;
    }

    private async Task<KubernetesStepResult> ApplyHostNamesAsync(KubernetesBundle bundle, CancellationToken cancellationToken)
    {
        if (bundle.HostNames.Count == 0) return new KubernetesStepResult(true, string.Empty);
        var read = await KubernetesTarget.RunAsync(_runner, "export PATH=\"/usr/local/bin:$PATH\"\nkubectl -n kube-system get configmap coredns -o jsonpath='{.data.Corefile}'\n", cancellationToken).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            _logger.LogError("event=kubernetes.host_names.coredns_read_failed error={Error}", read.StandardError.Trim());
            return new KubernetesStepResult(false, read.StandardError);
        }
        var updated = WithHostNames(read.StandardOutput, bundle.HostNames, bundle.Namespace);
        if (updated == read.StandardOutput.Replace("\r\n", "\n"))
            return new KubernetesStepResult(true, "Cluster DNS already answers the host names");
        var script = new StringBuilder("set -e\nexport PATH=\"/usr/local/bin:$PATH\"\nF=$(mktemp)\ncat > \"$F\" <<'CROSSPOSE_COREFILE'\n");
        script.Append(updated.TrimEnd('\n')).Append('\n');
        script.AppendLine("CROSSPOSE_COREFILE");
        script.AppendLine("kubectl -n kube-system create configmap coredns --from-file=Corefile=\"$F\" --dry-run=client -o yaml | kubectl replace -f - >/dev/null");
        script.AppendLine("rm -f \"$F\"");
        script.AppendLine("kubectl -n kube-system rollout restart deployment coredns >/dev/null && kubectl -n kube-system rollout status deployment coredns --timeout=120s >/dev/null");
        script.AppendLine($"echo 'Cluster DNS answers {string.Join(", ", bundle.HostNames.Select(h => h.Name))}'");
        return await Step("host-names", script.ToString(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts one CoreDNS rewrite per host name, answering with the name asked for, in front of the kubernetes plugin.</summary>
    internal static string WithHostNames(string corefile, IReadOnlyList<KubernetesHostName> hostNames, string ns)
    {
        var lines = corefile.Replace("\r\n", "\n").Split('\n').ToList();
        var begin = lines.FindIndex(l => l.Trim() == HostNamesBegin);
        var end = lines.FindIndex(l => l.Trim() == HostNamesEnd);
        if (begin >= 0 && end > begin) lines.RemoveRange(begin, end - begin + 1);

        var anchor = lines.FindIndex(l => l.TrimStart().StartsWith("kubernetes ", StringComparison.Ordinal));
        if (anchor < 0) anchor = lines.FindIndex(l => l.TrimEnd().EndsWith('{')) + 1;
        var indent = new string(' ', Math.Max(4, lines.ElementAtOrDefault(anchor)?.TakeWhile(c => c == ' ').Count() ?? 4));
        var block = new List<string> { indent + HostNamesBegin };
        foreach (var host in hostNames)
        {
            var target = $"{host.Service}.{ns}.svc.cluster.local";
            block.Add($"{indent}rewrite stop {{");
            block.Add($"{indent}    name exact {host.Name} {target}");
            block.Add($"{indent}    answer name {target} {host.Name}");
            block.Add($"{indent}}}");
        }
        block.Add(indent + HostNamesEnd);
        lines.InsertRange(anchor, block);
        return string.Join('\n', lines);
    }

    internal static string ForwardsScript(KubernetesBundle bundle)
    {
        var forwarded = bundle.HostNames.Where(h => h.Ports.Count > 0).ToList();
        if (forwarded.Count == 0) return string.Empty;
        var script = new StringBuilder("export PATH=\"/usr/local/bin:$PATH\"\nmkdir -p /run/crosspose\n");
        script.AppendLine(StopForwards(bundle));
        foreach (var host in forwarded)
        {
            var ports = string.Join(' ', host.Ports.Select(p => $"{p}:{p}"));
            var id = $"forward-{bundle.Release}-{host.Service}";
            // Restarted in a loop: a port-forward ends when the pod behind the Service is replaced.
            script.AppendLine($"setsid sh -c 'while true; do kubectl -n {bundle.Namespace} port-forward --address 0.0.0.0 svc/{host.Service} {ports}; sleep 2; done' >/var/log/crosspose-{id}.log 2>&1 < /dev/null &");
            script.AppendLine($"echo $! > /run/crosspose/{id}.pid");
            // WSL kills the forward if the script ends before setsid detaches it, so wait until it listens.
            script.AppendLine($"i=0; until grep -q 'Forwarding from' /var/log/crosspose-{id}.log || [ $i -ge 30 ]; do sleep 1; i=$((i+1)); done");
            script.AppendLine($"grep -q 'Forwarding from' /var/log/crosspose-{id}.log || echo 'event=kubernetes.forward_not_listening host={host.Name} log=/var/log/crosspose-{id}.log' >&2");
            script.AppendLine($"echo 'Forwarding {host.Name} ports {string.Join(",", host.Ports)} from the distro (log /var/log/crosspose-{id}.log)'");
        }
        return script.ToString();
    }

    private static string StopForwards(KubernetesBundle bundle)
    {
        var script = new StringBuilder();
        foreach (var host in bundle.HostNames.Where(h => h.Ports.Count > 0))
        {
            var pid = $"/run/crosspose/forward-{bundle.Release}-{host.Service}.pid";
            script.AppendLine($"if [ -f {pid} ]; then kill -- -$(cat {pid}) 2>/dev/null || kill $(cat {pid}) 2>/dev/null; rm -f {pid}; fi");
        }
        return script.ToString();
    }

    private static string Interpolated(string root, string relative) => Path.Combine(root, ".run", relative);

    private void WriteInterpolated(string root, string relative)
    {
        var target = Interpolated(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, KubernetesBundle.Interpolate(File.ReadAllText(Path.Combine(root, relative)), _environment));
    }

    private static string Tail(string text) => text.Length <= 800 ? text : text[^800..];
}
