using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Makes Docker Compose podman's compose provider inside the crosspose WSL distro, so <c>podman compose</c> runs the same
/// compose implementation as <c>docker compose</c> on Windows. The binary is the official release, verified by a pinned sha256;
/// podman-compose stays installed and is used instead when <c>compose.wsl.compose-provider</c> is <c>podman-compose</c>.
/// </summary>
public sealed class PodmanDockerComposeProviderCheck : ICheckFix
{
    public const string Version = "v5.8.1";
    public const string InstallPath = "/usr/local/bin/docker-compose";
    public const string ProviderConfFile = "200-crosspose-docker-compose.conf";

    public static readonly IReadOnlyDictionary<string, string> Sha256ByArch = new Dictionary<string, string>
    {
        ["x86_64"] = "cf2713394ca63900da5d00e0be12045634cea93a504e1ab2f2ae24eed7f2d359",
        ["aarch64"] = "e169103deb35aa6633a78eca0a2a0658275d573dd689a33c839c71badfa00cce"
    };

    public string Name => "podman-docker-compose";
    public string Description => "Makes Docker Compose podman's compose provider inside the crosspose WSL distro.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public ContainerPlatforms Platforms => ContainerPlatforms.Linux;

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        if (!CrossposeEnvironment.WslUsesDockerCompose)
            return CheckResult.Success("compose.wsl.compose-provider is podman-compose; Docker Compose is not needed.");

        var result = await RunScriptAsync(runner, null, "podman compose version 2>/dev/null\n", cancellationToken);
        if (IsDockerComposeProvider(result.StandardOutput))
            return CheckResult.Success(FirstLine(result.StandardOutput));
        return CheckResult.Failure($"podman compose does not run Docker Compose ({InstallPath} {Version} is not its provider).");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        if (!CrossposeEnvironment.WslUsesDockerCompose)
            return FixResult.Success("compose.wsl.compose-provider is podman-compose; nothing to do.");

        var install = await RunScriptAsync(runner, "root", InstallScript(), cancellationToken);
        if (!install.IsSuccess)
        {
            logger.LogWarning("event=doctor.podman_docker_compose.install_failed exit={ExitCode} output={Output}", install.ExitCode, FirstLine(install.StandardError + install.StandardOutput));
            return FixResult.Failure($"Could not install Docker Compose {Version}: {FirstLine(install.StandardError + install.StandardOutput)}");
        }

        // The default user's own drop-in loads after its containers.conf, so it wins over a podman-compose provider written there.
        var configure = await RunScriptAsync(runner, null, ConfigureScript(), cancellationToken);
        if (!configure.IsSuccess)
        {
            logger.LogWarning("event=doctor.podman_docker_compose.configure_failed exit={ExitCode}", configure.ExitCode);
            return FixResult.Failure("Could not make Docker Compose podman's compose provider.");
        }

        var verify = await RunScriptAsync(runner, null, "podman compose version 2>/dev/null\n", cancellationToken);
        if (!IsDockerComposeProvider(verify.StandardOutput))
        {
            logger.LogWarning("event=doctor.podman_docker_compose.verify_failed output={Output}", FirstLine(verify.StandardOutput));
            return FixResult.Failure("Docker Compose is installed but podman compose still runs another provider.");
        }
        return FixResult.Success($"podman compose now runs Docker Compose {Version}.");
    }

    public static bool IsDockerComposeProvider(string? output) =>
        output?.Contains("Docker Compose version", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Downloads the release for the distro's architecture, checks it against the pinned sha256, and only then installs it.</summary>
    public static string InstallScript()
    {
        var cases = string.Join("", Sha256ByArch.Select(kv => $"  {kv.Key}) sum={kv.Value} ;;\n"));
        return
            "set -e\n" +
            $"want={Version}\n" +
            $"if [ -x {InstallPath} ] && {InstallPath} version 2>/dev/null | grep -q \"$want\"; then exit 0; fi\n" +
            "arch=$(uname -m)\n" +
            "case \"$arch\" in\n" + cases +
            "  *) echo \"unsupported architecture $arch\" >&2; exit 3 ;;\n" +
            "esac\n" +
            "tmp=$(mktemp)\n" +
            "trap 'rm -f \"$tmp\"' EXIT\n" +
            $"url=https://github.com/docker/compose/releases/download/{Version}/docker-compose-linux-$arch\n" +
            "if command -v curl >/dev/null 2>&1; then curl -fsSL -o \"$tmp\" \"$url\"; else wget -qO \"$tmp\" \"$url\"; fi\n" +
            "echo \"$sum  $tmp\" | sha256sum -c - >/dev/null || { echo \"sha256 mismatch for $url\" >&2; exit 4; }\n" +
            $"install -m 0755 \"$tmp\" {InstallPath}\n";
    }

    public static string ConfigureScript() =>
        "d=\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/containers.conf.d\"\n" +
        "mkdir -p \"$d\"\n" +
        $"cat > \"$d/{ProviderConfFile}\" <<'CROSSPOSE_CONF'\n" +
        "[engine]\n" +
        $"compose_providers = [\"{InstallPath}\"]\n" +
        "compose_warning_logs = false\n" +
        "CROSSPOSE_CONF\n";

    private static Task<ProcessResult> RunScriptAsync(ProcessRunner runner, string? user, string script, CancellationToken cancellationToken)
    {
        var userArg = user is null ? string.Empty : $" -u {user}";
        return runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro}{userArg} -e sh -s", stdin: script, cancellationToken: cancellationToken);
    }

    private static string FirstLine(string? text) =>
        (text ?? string.Empty).Trim().Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
}
