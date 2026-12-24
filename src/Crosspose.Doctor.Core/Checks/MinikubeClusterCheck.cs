using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>Kubernetes bundles install into the minikube profile "crosspose" on the podman driver; this starts it when it is down.</summary>
public sealed class MinikubeClusterCheck : ICheckFix
{
    public string Name => "minikube-cluster";
    public string Description => $"Ensures the minikube cluster '{KubernetesTarget.Profile}' (podman driver, inside the crosspose WSL distro) is running.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public ContainerPlatforms Platforms => ContainerPlatforms.Kubernetes;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var status = await KubernetesTarget.RunAsync(runner, KubernetesTarget.StatusScript, cancellationToken);
        var state = status.StandardOutput.Trim();
        if (KubernetesTarget.IsRunning(state))
            return CheckResult.Success($"minikube profile '{KubernetesTarget.Profile}' is running.");
        logger.LogWarning("event=doctor.kubernetes.cluster_not_running profile={Profile} state={State}", KubernetesTarget.Profile, state);
        return CheckResult.Failure($"minikube profile '{KubernetesTarget.Profile}' is {(string.IsNullOrWhiteSpace(state) ? "unavailable" : state)}.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await KubernetesTarget.RunAsync(runner, KubernetesTarget.StartScript, cancellationToken);
        if (!result.IsSuccess)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            logger.LogWarning("event=doctor.kubernetes.cluster_start_failed profile={Profile} exit={Exit} error={Error}", KubernetesTarget.Profile, result.ExitCode, error.Trim());
            return FixResult.Failure($"Starting minikube failed. {error.Trim()}");
        }
        return FixResult.Success($"Started minikube profile '{KubernetesTarget.Profile}'.");
    }
}
