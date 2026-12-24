using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Orchestration;

/// <summary>
/// Podman's registry sign-in files inside the crosspose distro, and Docker's config.json that Docker Compose (as podman's compose
/// provider) pulls with. Credentials are read through a runner without an output handler and written through stdin, so they never
/// reach a log or window.
/// </summary>
public static class PodmanAuthFiles
{
    public const string ReadScript =
        // Podman logs in to $XDG_RUNTIME_DIR/containers/auth.json when that is set (WSL sets it, also for root), else /run/containers/<uid>/auth.json.
        "u=$(id -u); pf=\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/auth.json\"; " +
        "echo \"RAF=$REGISTRY_AUTH_FILE\"; " +
        "for rt in \"${XDG_RUNTIME_DIR:-/nonexistent}/containers/auth.json\" \"/run/containers/$u/auth.json\"; do printf 'RT='; [ -s \"$rt\" ] && base64 -w0 \"$rt\"; echo; done; " +
        "printf 'PF='; [ -s \"$pf\" ] && base64 -w0 \"$pf\"; echo; " +
        "printf 'RA='; [ -n \"$REGISTRY_AUTH_FILE\" ] && [ -s \"$REGISTRY_AUTH_FILE\" ] && base64 -w0 \"$REGISTRY_AUTH_FILE\"; echo; " +
        "dc=\"${DOCKER_CONFIG:-$HOME/.docker}/config.json\"; printf 'DC='; [ -s \"$dc\" ] && base64 -w0 \"$dc\"; echo\n";

    public const string PersistentPath = "\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/auth.json\"";
    public const string DockerConfigPath = "\"${DOCKER_CONFIG:-$HOME/.docker}/config.json\"";

    public sealed record AuthState(string? RegistryAuthFile, IReadOnlyList<string?> Runtimes, string? Persistent, string? RegistryAuthFileJson, string? DockerConfig, string? Error);

    /// <summary>Docker's config.json with every podman sign-in folded in (newest wins), and the registries that changed.</summary>
    public static (string? Merged, IReadOnlyList<string> Registries) DockerConfigPlan(AuthState state) =>
        MergeInto(DockerConfigSources(state.Runtimes, state.Persistent, state.RegistryAuthFileJson), state.DockerConfig);

    /// <summary>
    /// Copies podman's sign-ins into Docker's config.json when one is missing or older there, so a fresh <c>podman login</c>
    /// reaches Docker Compose pulls without a Doctor run. Returns the registries written; logs a warn line on failure.
    /// </summary>
    public static async Task<IReadOnlyList<string>> SyncDockerConfigAsync(ILogger logger, CancellationToken cancellationToken = default)
    {
        var state = await ReadAsync(logger, cancellationToken).ConfigureAwait(false);
        if (state.Error is not null) return [];
        var (merged, changed) = DockerConfigPlan(state);
        if (merged is null || changed.Count == 0) return [];
        var write = await RunScriptAsync(logger, WriteScript(merged, DockerConfigPath), cancellationToken).ConfigureAwait(false);
        if (!write.IsSuccess)
        {
            logger.LogWarning("event=compose.podman.docker_config_sync_failed exit={ExitCode}", write.ExitCode);
            return [];
        }
        return changed;
    }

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

    public static async Task<AuthState> ReadAsync(ILogger logger, CancellationToken cancellationToken)
    {
        var result = await RunScriptAsync(logger, ReadScript, cancellationToken);
        if (!result.IsSuccess)
        {
            logger.LogWarning("event=podman.auth.read_failed exit={ExitCode}", result.ExitCode);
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
    public static Task<ProcessResult> RunScriptAsync(ILogger logger, string script, CancellationToken cancellationToken) =>
        new ProcessRunner(logger).RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -e sh -s", stdin: script.Replace("\r\n", "\n"), cancellationToken: cancellationToken);

    private static string? Decode(string b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64.Trim())); }
        catch (FormatException) { return null; }
    }
}
