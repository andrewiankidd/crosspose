using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// A Kubernetes bundle runs on minikube inside the crosspose distro; this makes sure minikube, kubectl and helm are there.
/// The fix downloads each from its project's release URL and verifies the published checksum.
/// </summary>
public sealed class KubernetesToolsWslCheck : ICheckFix
{
    public string Name => "kubernetes-tools-wsl";
    public string Description => "Ensures minikube, kubectl and helm are installed inside the crosspose WSL distro for Kubernetes bundles.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public bool RequiresConnectivity => true;
    public ContainerPlatforms Platforms => ContainerPlatforms.Kubernetes;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var probe = await KubernetesTarget.RunAsync(runner, KubernetesTarget.ToolsProbeScript, cancellationToken);
        var tools = KubernetesTarget.ParseTools(probe.StandardOutput);
        var missing = new[] { "minikube", "kubectl", "helm" }.Where(t => !tools.TryGetValue(t, out var v) || v is null).ToList();
        if (missing.Count == 0)
            return CheckResult.Success(string.Join(", ", tools.Select(t => $"{t.Key} {t.Value}")));
        logger.LogWarning("event=doctor.kubernetes.tools_missing distro={Distro} missing={Missing}", CrossposeEnvironment.WslDistro, string.Join(",", missing));
        return CheckResult.Failure($"Missing inside '{CrossposeEnvironment.WslDistro}': {string.Join(", ", missing)}.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var result = await KubernetesTarget.RunAsync(runner, KubernetesTarget.ToolsInstallScript, cancellationToken);
        if (!result.IsSuccess)
        {
            var error = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            logger.LogWarning("event=doctor.kubernetes.tools_install_failed exit={Exit} error={Error}", result.ExitCode, error.Trim());
            return FixResult.Failure($"Installing minikube, kubectl and helm failed. {error.Trim()}");
        }
        return FixResult.Success("Installed minikube, kubectl and helm inside the crosspose WSL distro.");
    }
}
