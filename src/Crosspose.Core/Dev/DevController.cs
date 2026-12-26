using System.Diagnostics;
using System.Runtime.Versioning;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Dev;

public sealed record DevActionResult(bool Success, string Message);

/// <summary>Turns dev mode on and off for one deployment's services and reloads them after a change.</summary>
[SupportedOSPlatform("windows")]
public sealed class DevController
{
    private readonly string _root;
    private readonly ComposeOrchestrator _orchestrator;
    private readonly ProcessRunner _processRunner;
    private readonly ILogger _logger;
    private readonly string? _projectName;

    public DevController(string root, ComposeOrchestrator orchestrator, ProcessRunner processRunner, ILogger logger, string? projectName = null)
    {
        _root = root;
        _orchestrator = orchestrator;
        _processRunner = processRunner;
        _logger = logger;
        _projectName = projectName;
    }

    public string Root => _root;

    public DevManifest LoadManifest() => DevManifest.Load(_root);

    public DevState LoadState() => DevState.Load(_root);

    /// <summary>Host folder to offer for a variable: the one chosen before, else the expanded hint.</summary>
    public string? SuggestedPath(DevServiceEntry entry, string variable)
    {
        var state = LoadState();
        if (state.Services.TryGetValue(entry.Service, out var s) && s.Paths.TryGetValue(variable, out var chosen)) return chosen;
        var hint = entry.Mounts.FirstOrDefault(m => m.Variable == variable)?.Hint
                   ?? (entry.Build?.Variable == variable ? entry.Build.Hint : null);
        return DevHints.Expand(hint);
    }

    /// <summary>Saves the folders, switches the service into dev mode and recreates (or rebuilds) it.</summary>
    public async Task<DevActionResult> MountAsync(string service, IReadOnlyDictionary<string, string> paths, CancellationToken cancellationToken = default)
    {
        var entry = LoadManifest().Find(service);
        if (entry is null) return Fail(service, "no_dev_profile", $"No dev profile for '{service}' in this deployment.");

        foreach (var variable in entry.Variables)
        {
            if (!paths.TryGetValue(variable, out var path) || string.IsNullOrWhiteSpace(path))
                return Fail(service, "folder_not_set", $"Choose a folder for {Describe(entry, variable)}.");
            if (!Directory.Exists(path))
                return Fail(service, "folder_missing", $"Folder not found: {path}");
        }

        var state = LoadState();
        var svc = state.Get(service);
        svc.Enabled = true;
        foreach (var variable in entry.Variables) svc.Paths[variable] = Path.GetFullPath(paths[variable]);
        state.Save(_root);
        _logger.LogInformation("event=dev.mount service={Service} paths={Paths}", service, string.Join(";", entry.Variables.Select(v => $"{v}={svc.Paths[v]}")));

        return await ApplyAsync(entry, entry.Build is not null ? "rebuild" : "recreate", cancellationToken).ConfigureAwait(false);
    }

    public async Task<DevActionResult> UnmountAsync(string service, CancellationToken cancellationToken = default)
    {
        var entry = LoadManifest().Find(service);
        if (entry is null) return Fail(service, "no_dev_profile", $"No dev profile for '{service}' in this deployment.");
        var state = LoadState();
        var svc = state.Get(service);
        svc.Enabled = false;
        svc.Debug = false;
        state.Save(_root);
        _logger.LogInformation("event=dev.unmount service={Service}", service);
        return await ApplyAsync(entry, "recreate", cancellationToken).ConfigureAwait(false);
    }

    public async Task<DevActionResult> SetDebugAsync(string service, bool enabled, CancellationToken cancellationToken = default)
    {
        var entry = LoadManifest().Find(service);
        if (entry is null) return Fail(service, "no_dev_profile", $"No dev profile for '{service}' in this deployment.");
        if (entry.DebugOverride is null) return Fail(service, "no_debug_profile", $"The dev profile for '{service}' has no debug section.");
        var state = LoadState();
        var svc = state.Get(service);
        if (enabled && !svc.Enabled) return Fail(service, "dev_mode_off", "Mount a folder first; debugging applies on top of dev mode.");
        svc.Debug = enabled;
        state.Save(_root);
        _logger.LogInformation("event=dev.debug service={Service} enabled={Enabled}", service, enabled);
        return await ApplyAsync(entry, "recreate", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What a watched change triggers: the profile's commands, then its action.</summary>
    public async Task<DevActionResult> ReloadAsync(string service, CancellationToken cancellationToken = default)
    {
        var entry = LoadManifest().Find(service);
        if (entry is null) return Fail(service, "no_dev_profile", $"No dev profile for '{service}' in this deployment.");
        var started = Stopwatch.StartNew();

        foreach (var command in entry.Commands)
        {
            var commandResult = await RunCommandAsync(entry, command, cancellationToken).ConfigureAwait(false);
            if (!commandResult.Success) return commandResult;
        }

        var result = await ApplyAsync(entry, entry.EffectiveAction, cancellationToken).ConfigureAwait(false);
        if (result.Success)
            _logger.LogInformation("event=dev.reload service={Service} action={Action} ms={Ms}", service, entry.EffectiveAction, started.ElapsedMilliseconds);
        return result;
    }

    private async Task<DevActionResult> ApplyAsync(DevServiceEntry entry, string action, CancellationToken cancellationToken)
    {
        if (action == "none") return new DevActionResult(true, "No reload action configured.");

        var platform = entry.IsWindows ? ComposePlatform.Docker : ComposePlatform.Podman;
        ComposeExecutionRequest request = action switch
        {
            "restart" => new(_root, ComposeAction.Restart, null, Detached: true, ProjectName: _projectName,
                AdditionalArguments: new[] { entry.Service }, Platform: platform),
            "rebuild" => new(_root, ComposeAction.Up, null, Detached: true, ProjectName: _projectName,
                AdditionalArguments: new[] { "--no-deps", "--build", "--force-recreate", entry.Service }, Platform: platform),
            _ => new(_root, ComposeAction.Up, null, Detached: true, ProjectName: _projectName,
                AdditionalArguments: new[] { "--no-deps", "--force-recreate", entry.Service }, Platform: platform)
        };

        try
        {
            var result = await _orchestrator.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            var platformResult = platform == ComposePlatform.Docker ? result.DockerResult : result.PodmanResult;
            if (platformResult is null || !platformResult.Result.IsSuccess)
            {
                var error = platformResult is null
                    ? "compose did not run"
                    : LastLine(string.IsNullOrWhiteSpace(platformResult.Result.StandardError) ? platformResult.Result.StandardOutput : platformResult.Result.StandardError);
                return Fail(entry.Service, $"{action}_failed", $"{action} failed: {error}");
            }
            return new DevActionResult(true, $"{entry.Service}: {action} done.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "event=dev.apply.failed service={Service} action={Action}", entry.Service, action);
            return new DevActionResult(false, $"{action} failed: {ex.Message}");
        }
    }

    private async Task<DevActionResult> RunCommandAsync(DevServiceEntry entry, Crosspose.Core.Configuration.DekomposeDevCommand command, CancellationToken cancellationToken)
    {
        var label = string.IsNullOrWhiteSpace(command.Name) ? command.Run : command.Name!;
        ProcessResult result;
        if (command.In.Equals("host", StringComparison.OrdinalIgnoreCase))
        {
            var state = LoadState().Get(entry.Service);
            var workingDirectory = entry.Variables.Select(v => state.Paths.GetValueOrDefault(v)).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));
            result = await _processRunner.RunAsync("cmd.exe", $"/d /s /c \"{command.Run}\"", workingDirectory: workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var shell = entry.IsWindows
                ? new[] { "powershell", "-NoProfile", "-Command" }
                : new[] { "sh", "-c" };
            var args = new List<string> { "-T", entry.Service };
            args.AddRange(shell);
            args.Add(QuoteArgument(command.Run));
            var platform = entry.IsWindows ? ComposePlatform.Docker : ComposePlatform.Podman;
            var composeResult = await _orchestrator.ExecuteAsync(
                new ComposeExecutionRequest(_root, ComposeAction.Exec, null, ProjectName: _projectName, AdditionalArguments: args, Platform: platform),
                cancellationToken).ConfigureAwait(false);
            var platformResult = platform == ComposePlatform.Docker ? composeResult.DockerResult : composeResult.PodmanResult;
            if (platformResult is null) return Fail(entry.Service, "command_failed", $"Command '{label}' did not run.");
            result = platformResult.Result;
        }

        if (!result.IsSuccess)
        {
            var error = LastLine(string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError);
            return Fail(entry.Service, "command_failed", $"Command '{label}' failed (exit {result.ExitCode}): {error}");
        }
        _logger.LogInformation("event=dev.command service={Service} command={Command}", entry.Service, label);
        return new DevActionResult(true, $"Command '{label}' done.");
    }

    // Arguments are joined into one command line; wrap so both Windows argv parsing and the WSL shell keep it as one argument.
    internal static string QuoteArgument(string value) => "\"" + value.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"") + "\"";

    private DevActionResult Fail(string service, string reason, string message)
    {
        _logger.LogError("event=dev.failed service={Service} reason={Reason} message={Message}", service, reason, message);
        return new DevActionResult(false, message);
    }

    private static string Describe(DevServiceEntry entry, string variable) =>
        entry.Mounts.FirstOrDefault(m => m.Variable == variable)?.Target is { } target ? $"mount {target}" : "the build context";

    // podman compose ends with its own "Error: executing <provider> ..." line; the cause is the provider's line before it.
    internal static string LastLine(string? text)
    {
        var lines = (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.LastOrDefault(l => !l.StartsWith("Error: executing ", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? string.Empty;
    }
}
