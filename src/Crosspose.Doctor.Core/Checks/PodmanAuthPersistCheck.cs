using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using AuthState = Crosspose.Core.Orchestration.PodmanAuthFiles.AuthState;
using Microsoft.Extensions.Logging;

namespace Crosspose.Doctor.Core.Checks;

/// <summary>
/// Keeps Podman registry sign-ins across WSL restarts. A plain <c>podman login</c> writes to the runtime auth file,
/// which lives on tmpfs and is gone after the distro restarts; Podman also reads the user's persistent
/// <c>~/.config/containers/auth.json</c>, so the fix copies sign-ins found only in the runtime file there.
/// Docker Compose, as podman's compose provider, pulls with <c>~/.docker/config.json</c> instead, so the fix copies every sign-in there too.
/// Credentials are read through a runner without an output handler and written through stdin, so they never reach a log or window.
/// </summary>
public sealed class PodmanAuthPersistCheck : ICheckFix
{
    public const string PersistentPath = PodmanAuthFiles.PersistentPath;
    public const string DockerConfigPath = PodmanAuthFiles.DockerConfigPath;

    public string Name => "podman-auth-persist";
    public string Description => "Keeps Podman registry sign-ins in the persistent auth file and Docker's config.json, so a WSL restart does not drop them and Docker Compose can pull.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public bool AutoFix => true;
    public IReadOnlyList<string> AutoFixRequires => ["wsl", "podman-wsl"];

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var state = await ReadAsync(logger, cancellationToken);
        if (state.Error is not null) return CheckResult.Failure(state.Error);

        var problems = new List<string>();
        var missing = PersistentPlan(state).Registries;
        if (missing.Count > 0)
            problems.Add($"Podman sign-ins for {string.Join(", ", missing)} are only in the runtime auth file and are lost when WSL restarts.");
        var dockerMissing = DockerConfigPlan(state).Registries;
        if (dockerMissing.Count > 0)
            problems.Add($"Podman sign-ins for {string.Join(", ", dockerMissing)} are missing from Docker's config.json, so Docker Compose pulls fail with 401.");
        if (problems.Count > 0) return CheckResult.Failure(string.Join(" ", problems));

        return string.IsNullOrWhiteSpace(state.RegistryAuthFile)
            ? CheckResult.Success("Podman registry sign-ins are persisted and in Docker's config.json.")
            : CheckResult.Success($"Podman uses REGISTRY_AUTH_FILE ({state.RegistryAuthFile}); its sign-ins are in Docker's config.json.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var state = await ReadAsync(logger, cancellationToken);
        if (state.Error is not null) return FixResult.Failure(state.Error);

        var done = new List<string>();
        var (merged, missing) = PersistentPlan(state);
        if (merged is not null && missing.Count > 0)
        {
            var write = await RunScriptAsync(logger, WriteScript(merged), cancellationToken);
            if (!write.IsSuccess)
            {
                logger.LogWarning("event=doctor.podman_auth_persist.write_failed exit={ExitCode}", write.ExitCode);
                return FixResult.Failure("Could not write the persistent Podman auth file.");
            }
            done.Add($"Persisted Podman sign-ins for {string.Join(", ", missing)}.");
        }

        var (dockerMerged, dockerMissing) = DockerConfigPlan(state);
        if (dockerMerged is not null && dockerMissing.Count > 0)
        {
            var write = await RunScriptAsync(logger, WriteScript(dockerMerged, DockerConfigPath), cancellationToken);
            if (!write.IsSuccess)
            {
                logger.LogWarning("event=doctor.podman_auth_persist.docker_config_write_failed exit={ExitCode}", write.ExitCode);
                return FixResult.Failure("Could not write Docker's config.json in the crosspose WSL distro.");
            }
            done.Add($"Copied Podman sign-ins for {string.Join(", ", dockerMissing)} into Docker's config.json.");
        }

        return FixResult.Success(done.Count == 0 ? "Nothing to persist." : string.Join(" ", done));
    }

    // With REGISTRY_AUTH_FILE set podman logs in there, so nothing is held only on tmpfs.
    private static (string? Merged, IReadOnlyList<string> Registries) PersistentPlan(AuthState state) =>
        string.IsNullOrWhiteSpace(state.RegistryAuthFile) ? MergeAll(state.Runtimes, state.Persistent) : (null, []);

    private static (string? Merged, IReadOnlyList<string> Registries) DockerConfigPlan(AuthState state) =>
        CrossposeEnvironment.WslUsesDockerCompose
            ? PodmanAuthFiles.DockerConfigPlan(state)
            : (null, []);

    /// <summary>Like <see cref="MergeAll"/>, but only reports registries whose final entry differs from the target's.</summary>
    public static (string? Merged, IReadOnlyList<string> Registries) MergeInto(IEnumerable<string?> sources, string? targetJson) =>
        PodmanAuthFiles.MergeInto(sources, targetJson);

    public static IEnumerable<string?> DockerConfigSources(IEnumerable<string?> runtimes, string? persistent, string? registryAuthFile) =>
        PodmanAuthFiles.DockerConfigSources(runtimes, persistent, registryAuthFile);

    public static (string? Merged, IReadOnlyList<string> Registries) Merge(string? runtimeJson, string? persistentJson) =>
        PodmanAuthFiles.Merge(runtimeJson, persistentJson);

    public static (string? Merged, IReadOnlyList<string> Registries) MergeAll(IEnumerable<string?> runtimeJsons, string? persistentJson) =>
        PodmanAuthFiles.MergeAll(runtimeJsons, persistentJson);

    public static string WriteScript(string mergedJson, string targetPath = PersistentPath) => PodmanAuthFiles.WriteScript(mergedJson, targetPath);

    private static Task<AuthState> ReadAsync(ILogger logger, CancellationToken cancellationToken) => PodmanAuthFiles.ReadAsync(logger, cancellationToken);

    private static Task<ProcessResult> RunScriptAsync(ILogger logger, string script, CancellationToken cancellationToken) =>
        PodmanAuthFiles.RunScriptAsync(logger, script, cancellationToken);
}
