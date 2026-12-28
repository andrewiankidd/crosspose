using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Bundles;

/// <summary>Registry sign-in before a bundle deploys and its post-up hooks after.</summary>
public static class BundleRunner
{
    private const string AcrTokenUser = "00000000-0000-0000-0000-000000000000";

    /// <summary>
    /// Signs podman (and docker when <paramref name="includeDocker"/>) in to each registry that isn't signed in yet.
    /// Azure Container Registry hosts use an az acr token; others must already be signed in. Returns the registries still not signed in.
    /// </summary>
    public static async Task<IReadOnlyList<string>> SignInAsync(BundleManifest m, ProcessRunner runner, ILogger logger, bool includeDocker, CancellationToken ct = default)
    {
        var missing = new List<string>();
        var distro = CrossposeEnvironment.WslDistro;
        foreach (var registry in m.Registries.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()))
        {
            var podmanIn = (await runner.RunAsync("wsl", $"-d {distro} -- podman login --get-login {registry}", cancellationToken: ct)).IsSuccess;
            var dockerIn = !includeDocker || await DockerSignedInAsync(runner, registry, ct);
            if (podmanIn && dockerIn) { logger.LogInformation("event=bundle.registry.signed_in registry={Registry}", registry); continue; }

            if (!registry.EndsWith(".azurecr.io", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("event=bundle.registry.sign_in_needed registry={Registry} reason=not_acr", registry);
                missing.Add(registry);
                continue;
            }
            var name = registry.Split('.')[0];
            var token = await runner.RunAsync("az", $"acr login --name {name} --expose-token --query accessToken -o tsv", cancellationToken: ct);
            if (!token.IsSuccess || string.IsNullOrWhiteSpace(token.StandardOutput))
            {
                logger.LogWarning("event=bundle.registry.token_failed registry={Registry} error={Error} hint=run 'az login' first", registry, token.StandardError.Trim());
                missing.Add(registry);
                continue;
            }
            var t = token.StandardOutput.Trim();
            var ok = podmanIn || (await runner.RunAsync("wsl", $"-d {distro} -- podman login {registry} --username {AcrTokenUser} --password-stdin", stdin: t, cancellationToken: ct)).IsSuccess;
            if (!dockerIn) ok &= (await runner.RunAsync("docker", $"login {registry} --username {AcrTokenUser} --password-stdin", stdin: t, cancellationToken: ct)).IsSuccess;
            logger.LogInformation("event=bundle.registry.sign_in registry={Registry} ok={Ok}", registry, ok);
            if (!ok) missing.Add(registry);
        }
        return missing;
    }

    private static async Task<bool> DockerSignedInAsync(ProcessRunner runner, string registry, CancellationToken ct)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker", "config.json");
        if (!File.Exists(path)) return false;
        var json = await File.ReadAllTextAsync(path, ct);
        return json.Contains($"\"{registry}\"", StringComparison.OrdinalIgnoreCase);
    }

    public sealed record HookResult(string Name, bool Succeeded, int ExitCode);

    /// <summary>Runs the post-up hooks in order from the bundle root, with the bundle's generated environment. Stops at the first failure.</summary>
    public static async Task<IReadOnlyList<HookResult>> RunPostUpAsync(BundleManifest m, IReadOnlyDictionary<string, string> env, ProcessRunner runner, ILogger logger, CancellationToken ct = default)
    {
        var results = new List<HookResult>();
        foreach (var hook in m.Hooks.PostUp)
        {
            var r = await RunHookAsync(m, hook, env, runner, logger, ct);
            results.Add(r);
            if (!r.Succeeded) break;
        }
        return results;
    }

    /// <summary>Runs the bundle's deploy step, which replaces crosspose's own compose up.</summary>
    public static Task<HookResult> RunDeployAsync(BundleManifest m, IReadOnlyDictionary<string, string> env, ProcessRunner runner, ILogger logger, CancellationToken ct = default) =>
        m.Deploy is { } deploy
            ? RunHookAsync(m, string.IsNullOrWhiteSpace(deploy.Name) ? With(deploy, "deploy") : deploy, env, runner, logger, ct)
            : throw new InvalidOperationException("event=bundle.deploy.not_set");

    private static BundleHook With(BundleHook h, string name) => new() { Name = name, Run = h.Run, Args = h.Args, Shell = h.Shell, TimeoutMinutes = h.TimeoutMinutes };

    private static async Task<HookResult> RunHookAsync(BundleManifest m, BundleHook hook, IReadOnlyDictionary<string, string> env, ProcessRunner runner, ILogger logger, CancellationToken ct)
    {
        var script = Path.GetFullPath(Path.Combine(m.Root, hook.Run));
        if (!script.StartsWith(m.Root, StringComparison.OrdinalIgnoreCase) || !File.Exists(script))
        {
            logger.LogWarning("event=bundle.hook.missing hook={Hook} run={Run}", hook.Name, hook.Run);
            return new HookResult(hook.Name, false, -1);
        }
        var (command, arguments, environment) = await BuildAsync(hook, script, env, runner, ct);
        logger.LogInformation("event=bundle.hook.start hook={Hook} command={Command}", hook.Name, command);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, hook.TimeoutMinutes)));
        ProcessResult r;
        try { r = await runner.RunAsync(command, arguments, environment, m.Root, cancellationToken: cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("event=bundle.hook.timeout hook={Hook} minutes={Minutes}", hook.Name, hook.TimeoutMinutes);
            return new HookResult(hook.Name, false, -1);
        }
        logger.LogInformation("event=bundle.hook.done hook={Hook} exit={Exit}", hook.Name, r.ExitCode);
        return new HookResult(hook.Name, r.IsSuccess, r.ExitCode);
    }

    /// <summary>Replaces every secret value in a line of output with ***.</summary>
    public static string Mask(string line, IReadOnlyDictionary<string, string> env)
    {
        foreach (var v in env.Values.Where(v => v.Length >= 4).OrderByDescending(v => v.Length))
            line = line.Replace(v, "***", StringComparison.Ordinal);
        return line;
    }

    private static async Task<(string, string, IReadOnlyDictionary<string, string>)> BuildAsync(BundleHook hook, string script, IReadOnlyDictionary<string, string> env, ProcessRunner runner, CancellationToken ct)
    {
        var args = string.Join(' ', hook.Args.Select(Quote));
        switch (hook.Shell.Trim().ToLowerInvariant())
        {
            case "sh":
                var wslEnv = new Dictionary<string, string>(env) { ["WSLENV"] = string.Join(':', env.Keys.Append(Environment.GetEnvironmentVariable("WSLENV") ?? string.Empty).Where(k => k.Length > 0)) };
                return ("wsl", $"-d {CrossposeEnvironment.WslDistro} -- sh {Quote(ToWslPath(script))} {args}".TrimEnd(), wslEnv);
            case "powershell":
                return ("powershell", $"-NoProfile -ExecutionPolicy Bypass -File {Quote(script)} {args}".TrimEnd(), env);
            default:
                var hasPwsh = (await runner.RunAsync("pwsh", "-NoProfile -Command $PSVersionTable.PSVersion.Major", cancellationToken: ct)).IsSuccess;
                return (hasPwsh ? "pwsh" : "powershell", $"-NoProfile -ExecutionPolicy Bypass -File {Quote(script)} {args}".TrimEnd(), env);
        }
    }

    public static string ToWslPath(string windowsPath)
    {
        var p = Path.GetFullPath(windowsPath);
        return p.Length > 2 && p[1] == ':' ? $"/mnt/{char.ToLowerInvariant(p[0])}{p[2..].Replace('\\', '/')}" : p.Replace('\\', '/');
    }

    private static string Quote(string a) => a.Length > 0 && a.IndexOfAny(new[] { ' ', '"', '\t' }) < 0 ? a : "\"" + a.Replace("\"", "\\\"") + "\"";
}
