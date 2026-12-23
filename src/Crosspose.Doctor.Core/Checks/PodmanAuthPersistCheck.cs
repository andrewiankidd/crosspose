using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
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
    private const string ReadScript =
        // Podman logs in to $XDG_RUNTIME_DIR/containers/auth.json when that is set (WSL sets it, also for root), else /run/containers/<uid>/auth.json.
        "u=$(id -u); pf=\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/auth.json\"; " +
        "echo \"RAF=$REGISTRY_AUTH_FILE\"; " +
        "for rt in \"${XDG_RUNTIME_DIR:-/nonexistent}/containers/auth.json\" \"/run/containers/$u/auth.json\"; do printf 'RT='; [ -s \"$rt\" ] && base64 -w0 \"$rt\"; echo; done; " +
        "printf 'PF='; [ -s \"$pf\" ] && base64 -w0 \"$pf\"; echo; " +
        "printf 'RA='; [ -n \"$REGISTRY_AUTH_FILE\" ] && [ -s \"$REGISTRY_AUTH_FILE\" ] && base64 -w0 \"$REGISTRY_AUTH_FILE\"; echo; " +
        "dc=\"${DOCKER_CONFIG:-$HOME/.docker}/config.json\"; printf 'DC='; [ -s \"$dc\" ] && base64 -w0 \"$dc\"; echo\n";

    public const string PersistentPath = "\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/auth.json\"";
    public const string DockerConfigPath = "\"${DOCKER_CONFIG:-$HOME/.docker}/config.json\"";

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
            ? MergeInto(DockerConfigSources(state.Runtimes, state.Persistent, state.RegistryAuthFileJson), state.DockerConfig)
            : (null, []);

    /// <summary>Like <see cref="MergeAll"/>, but only reports registries whose final entry differs from the target's, so sources that disagree do not rewrite it every pass.</summary>
    public static (string? Merged, IReadOnlyList<string> Registries) MergeInto(IEnumerable<string?> sources, string? targetJson)
    {
        var (merged, _) = MergeAll(sources, targetJson);
        if (merged is null) return (null, []);
        var before = ParseObject(targetJson)?["auths"] as JsonObject;
        var after = ParseObject(merged)?["auths"] as JsonObject;
        var changed = after is null ? [] : after
            .Where(kv => kv.Value is not null && !(before?[kv.Key] is { } old && JsonNode.DeepEquals(old, kv.Value)))
            .Select(kv => kv.Key)
            .ToList();
        return (changed.Count == 0 ? null : merged, changed);
    }

    /// <summary>Every file podman signs in with, in the order podman prefers them last, so the newest sign-in wins in Docker's config.json.</summary>
    public static IEnumerable<string?> DockerConfigSources(IEnumerable<string?> runtimes, string? persistent, string? registryAuthFile) =>
        new[] { persistent }.Concat(runtimes).Append(registryAuthFile);

    /// <summary>
    /// Copies the runtime file's <c>auths</c> entries that the persistent file lacks or holds differently into the persistent document.
    /// Returns the merged document (null when the runtime file has no entries) and the registries it added or updated.
    /// </summary>
    public static (string? Merged, IReadOnlyList<string> Registries) Merge(string? runtimeJson, string? persistentJson)
    {
        if (ParseObject(runtimeJson)?["auths"] is not JsonObject runtimeAuths || runtimeAuths.Count == 0)
            return (null, []);

        var persistent = ParseObject(persistentJson) ?? new JsonObject();
        if (persistent["auths"] is not JsonObject persistentAuths)
        {
            persistentAuths = new JsonObject();
            persistent["auths"] = persistentAuths;
        }

        var changed = new List<string>();
        foreach (var (registry, entry) in runtimeAuths)
        {
            if (entry is null) continue;
            if (persistentAuths[registry] is { } existing && JsonNode.DeepEquals(existing, entry)) continue;
            persistentAuths[registry] = entry.DeepClone();
            changed.Add(registry);
        }

        return (changed.Count == 0 ? null : persistent.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), changed);
    }

    /// <summary>Folds every runtime auth file into the persistent document, in order.</summary>
    public static (string? Merged, IReadOnlyList<string> Registries) MergeAll(IEnumerable<string?> runtimeJsons, string? persistentJson)
    {
        var current = persistentJson;
        var changed = new List<string>();
        foreach (var runtime in runtimeJsons)
        {
            var (merged, registries) = Merge(runtime, current);
            if (merged is null) continue;
            current = merged;
            changed.AddRange(registries.Where(r => !changed.Contains(r, StringComparer.OrdinalIgnoreCase)));
        }
        return (changed.Count == 0 ? null : current, changed);
    }

    private static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private sealed record AuthState(string? RegistryAuthFile, IReadOnlyList<string?> Runtimes, string? Persistent, string? RegistryAuthFileJson, string? DockerConfig, string? Error);

    private static async Task<AuthState> ReadAsync(ILogger logger, CancellationToken cancellationToken)
    {
        var result = await RunScriptAsync(logger, ReadScript, cancellationToken);
        if (!result.IsSuccess)
        {
            logger.LogWarning("event=doctor.podman_auth_persist.read_failed exit={ExitCode}", result.ExitCode);
            return new AuthState(null, [], null, null, null, "Could not read the Podman auth files in the crosspose WSL distro.");
        }

        string? raf = null, pf = null, ra = null, dc = null;
        var runtimes = new List<string?>();
        foreach (var line in result.StandardOutput.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (l.StartsWith("RAF=", StringComparison.Ordinal)) raf = l[4..];
            else if (l.StartsWith("RT=", StringComparison.Ordinal)) runtimes.Add(Decode(l[3..]));
            else if (l.StartsWith("PF=", StringComparison.Ordinal)) pf = Decode(l[3..]);
            else if (l.StartsWith("RA=", StringComparison.Ordinal)) ra = Decode(l[3..]);
            else if (l.StartsWith("DC=", StringComparison.Ordinal)) dc = Decode(l[3..]);
        }
        return new AuthState(raf, runtimes, pf, ra, dc, null);
    }

    /// <summary>The merged file travels inside the script on stdin, never on a command line.</summary>
    public static string WriteScript(string mergedJson, string targetPath = PersistentPath) =>
        $"pf={targetPath}\n" +
        "mkdir -p \"$(dirname \"$pf\")\" && umask 077 && base64 -d > \"$pf.tmp\" <<'CROSSPOSE_AUTH'\n" +
        Convert.ToBase64String(Encoding.UTF8.GetBytes(mergedJson)) + "\n" +
        "CROSSPOSE_AUTH\n" +
        "mv \"$pf.tmp\" \"$pf\"\n";

    // Scripts go through stdin (sh -s) so neither quoting nor credentials touch the wsl command line, and a runner
    // of its own, with no output handler, keeps the auth file contents out of any log or window.
    private static Task<ProcessResult> RunScriptAsync(ILogger logger, string script, CancellationToken cancellationToken) =>
        new ProcessRunner(logger).RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -e sh -s", stdin: script.Replace("\r\n", "\n"), cancellationToken: cancellationToken);

    private static string? Decode(string b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64.Trim())); }
        catch (FormatException) { return null; }
    }
}
