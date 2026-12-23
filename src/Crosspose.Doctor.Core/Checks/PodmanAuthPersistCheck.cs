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
/// Credentials are read through a runner without an output handler and written through stdin, so they never reach a log or window.
/// </summary>
public sealed class PodmanAuthPersistCheck : ICheckFix
{
    private const string ReadScript =
        // Podman logs in to $XDG_RUNTIME_DIR/containers/auth.json when that is set (WSL sets it, also for root), else /run/containers/<uid>/auth.json.
        "u=$(id -u); pf=\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/auth.json\"; " +
        "echo \"RAF=$REGISTRY_AUTH_FILE\"; " +
        "for rt in \"${XDG_RUNTIME_DIR:-/nonexistent}/containers/auth.json\" \"/run/containers/$u/auth.json\"; do printf 'RT='; [ -s \"$rt\" ] && base64 -w0 \"$rt\"; echo; done; " +
        "printf 'PF='; [ -s \"$pf\" ] && base64 -w0 \"$pf\"; echo\n";

    public string Name => "podman-auth-persist";
    public string Description => "Keeps Podman registry sign-ins in the persistent auth file so a WSL restart does not drop them.";
    public bool IsAdditional => false;
    public string AdditionalKey => string.Empty;
    public bool CanFix => true;
    public bool AutoFix => true;
    public IReadOnlyList<string> AutoFixRequires => ["wsl", "podman-wsl"];

    public async Task<CheckResult> RunAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var state = await ReadAsync(logger, cancellationToken);
        if (state.Error is not null) return CheckResult.Failure(state.Error);
        if (!string.IsNullOrWhiteSpace(state.RegistryAuthFile))
            return CheckResult.Success($"Podman uses REGISTRY_AUTH_FILE ({state.RegistryAuthFile}).");

        var (_, missing) = MergeAll(state.Runtimes, state.Persistent);
        return missing.Count == 0
            ? CheckResult.Success("No Podman registry sign-in is held only in the runtime auth file.")
            : CheckResult.Failure($"Podman sign-ins for {string.Join(", ", missing)} are only in the runtime auth file and are lost when WSL restarts.");
    }

    public async Task<FixResult> FixAsync(ProcessRunner runner, ILogger logger, CancellationToken cancellationToken)
    {
        var state = await ReadAsync(logger, cancellationToken);
        if (state.Error is not null) return FixResult.Failure(state.Error);

        var (merged, missing) = MergeAll(state.Runtimes, state.Persistent);
        if (merged is null || missing.Count == 0)
            return FixResult.Success("Nothing to persist.");

        var write = await RunScriptAsync(logger, WriteScript(merged), cancellationToken);
        if (!write.IsSuccess)
        {
            logger.LogWarning("event=doctor.podman_auth_persist.write_failed exit={ExitCode}", write.ExitCode);
            return FixResult.Failure("Could not write the persistent Podman auth file.");
        }

        return FixResult.Success($"Persisted Podman sign-ins for {string.Join(", ", missing)}.");
    }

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

    private sealed record AuthState(string? RegistryAuthFile, IReadOnlyList<string?> Runtimes, string? Persistent, string? Error);

    private static async Task<AuthState> ReadAsync(ILogger logger, CancellationToken cancellationToken)
    {
        var result = await RunScriptAsync(logger, ReadScript, cancellationToken);
        if (!result.IsSuccess)
        {
            logger.LogWarning("event=doctor.podman_auth_persist.read_failed exit={ExitCode}", result.ExitCode);
            return new AuthState(null, [], null, "Could not read the Podman auth files in the crosspose WSL distro.");
        }

        string? raf = null, pf = null;
        var runtimes = new List<string?>();
        foreach (var line in result.StandardOutput.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (l.StartsWith("RAF=", StringComparison.Ordinal)) raf = l[4..];
            else if (l.StartsWith("RT=", StringComparison.Ordinal)) runtimes.Add(Decode(l[3..]));
            else if (l.StartsWith("PF=", StringComparison.Ordinal)) pf = Decode(l[3..]);
        }
        return new AuthState(raf, runtimes, pf, null);
    }

    /// <summary>The merged file travels inside the script on stdin, never on a command line.</summary>
    public static string WriteScript(string mergedJson) =>
        "pf=\"${XDG_CONFIG_HOME:-$HOME/.config}/containers/auth.json\"\n" +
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
