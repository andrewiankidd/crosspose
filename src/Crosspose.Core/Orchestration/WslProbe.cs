using Crosspose.Core.Diagnostics;

namespace Crosspose.Core.Orchestration;

public sealed record WslProbeResult(bool Responsive, bool Hung, string Detail);

/// <summary>
/// Asks a distro for a new session with a time limit. A WSL VM can stop accepting sessions while still listed as
/// Running (Wsl/Service/0x8007274c); without a limit every caller then waits for ever.
/// </summary>
public static class WslProbe
{
    public const string NotRespondingCode = "0x8007274c";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);

    public static async Task<WslProbeResult> ProbeAsync(ProcessRunner runner, string distro, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            var result = await runner.RunAsync("wsl", $"-d {distro} -- echo ok", cancellationToken: limit.Token).ConfigureAwait(false);
            return Classify(distro, result.IsSuccess, result.StandardOutput + "\n" + result.StandardError, timedOut: false, result.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Classify(distro, false, string.Empty, timedOut: true);
        }
    }

    /// <param name="exitCode">wsl.exe ends with -1 and prints nothing (under WSL_UTF8) when the service cannot reach the VM.</param>
    public static WslProbeResult Classify(string distro, bool succeeded, string output, bool timedOut, int? exitCode = null)
    {
        var text = output.Replace("\0", string.Empty);
        if (succeeded && text.Contains("ok", StringComparison.Ordinal))
            return new WslProbeResult(true, false, $"WSL distro '{distro}' accepts sessions.");
        var silentServiceFailure = exitCode == -1 && string.IsNullOrWhiteSpace(text);
        if (timedOut || silentServiceFailure || text.Contains(NotRespondingCode, StringComparison.OrdinalIgnoreCase))
            return new WslProbeResult(false, true,
                $"WSL distro '{distro}' is registered but not responding to new sessions{(timedOut ? " (no answer in time)" : $" (Wsl/Service/{NotRespondingCode})")}. Terminating it recovers it (wsl --terminate {distro}); containers running in it stop.");
        var first = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return new WslProbeResult(false, false, $"WSL distro '{distro}' is registered but not accessible{(first is null ? "." : $": {first}")}");
    }
}
