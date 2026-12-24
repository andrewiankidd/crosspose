using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Orchestration;

/// <summary>
/// Stops the crosspose distro's podman containers and flushes its disk before WSL is shut down: stopping WSL under running
/// containers has zeroed podman's storage. Only acts when the distro is running, and gives up after a timeout so a frozen WSL
/// still gets its shutdown.
/// </summary>
public static class WslPodmanStop
{
    public const string StopScript = "podman stop -a -t 30 >/dev/null 2>&1; sync";

    public static bool IsRunning(string? runningListOutput, string distro) =>
        (runningListOutput ?? string.Empty).Replace("\0", string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(l => string.Equals(l.Trim(), distro, StringComparison.OrdinalIgnoreCase));

    public static async Task StopBeforeShutdownAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var distro = CrossposeEnvironment.WslDistro;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        try
        {
            var running = await runner.RunAsync("wsl", "--list --running --quiet", cancellationToken: cts.Token).ConfigureAwait(false);
            if (!IsRunning(running.StandardOutput, distro)) return;
            var stop = await runner.RunAsync("wsl", $"-d {distro} -u root -e sh -c \"{StopScript}\"", cancellationToken: cts.Token).ConfigureAwait(false);
            if (!stop.IsSuccess)
                logger.LogWarning("event=wsl.podman_stop_before_shutdown_failed distro={Distro} exit={Exit}", distro, stop.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("event=wsl.podman_stop_before_shutdown_timeout distro={Distro}", distro);
        }
    }
}
