using System.Runtime.Versioning;
using Crosspose.Core.Configuration;
using Crosspose.Core.Deployment;
using Crosspose.Core.Dev;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

/// <summary><c>crosspose dev ...</c>: mount local folders over services that have a dev profile, watch and reload them.</summary>
internal static class DevCommand
{
    public static void PrintUsage()
    {
        Console.WriteLine("Dev mode (services with a dev profile in the chart's dekompose config):");
        Console.WriteLine("  dev ls                               List dev-capable services, their mount points and state.");
        Console.WriteLine("  dev mount <service> [<folder>...] [--build <folder>]");
        Console.WriteLine("                                       Mount folders (in mount order; hints fill gaps), recreate or rebuild.");
        Console.WriteLine("  dev unmount <service>                Leave dev mode and recreate from the image.");
        Console.WriteLine("  dev debug <service> on|off           Apply the profile's debug overrides.");
        Console.WriteLine("  dev reload <service>                 Run the profile's commands, then its reload action.");
        Console.WriteLine("  dev watch [<service>...]             Watch dev folders and reload on change (Ctrl+C to stop).");
        Console.WriteLine("  All dev commands take [--dir <path>] or [--project <name>] to pick the deployment.");
    }

    [SupportedOSPlatform("windows")]
    public static async Task<int> RunAsync(string[] args, ComposeOrchestrator orchestrator, ProcessRunner processRunner, ILogger logger)
    {
        var positional = new List<string>();
        string? dir = null;
        string? project = null;
        string? build = null;
        var queue = new Queue<string>(args);
        while (queue.Count > 0)
        {
            var token = queue.Dequeue();
            switch (token)
            {
                case "--dir" or "--directory" when queue.Count > 0: dir = queue.Dequeue(); break;
                case "--project" when queue.Count > 0: project = queue.Dequeue(); break;
                case "--build" when queue.Count > 0: build = queue.Dequeue(); break;
                default: positional.Add(token); break;
            }
        }

        if (positional.Count == 0 || positional[0] is "--help" or "-h")
        {
            PrintUsage();
            return positional.Count == 0 ? 1 : 0;
        }

        var root = ResolveRoot(dir, project);
        if (root is null)
        {
            logger.LogError("event=dev.failed reason=deployment_not_found dir={Dir} project={Project}", dir, project);
            Console.WriteLine("Deployment not found. Pass --dir <path> or --project <name>.");
            return 1;
        }

        var controller = new DevController(root, orchestrator, processRunner, logger, project);
        var manifest = controller.LoadManifest();
        if (manifest.Services.Count == 0)
        {
            Console.WriteLine($"No dev profiles in {root}. Add a dev: section to the chart's dekompose config and dekompose again.");
            return 1;
        }

        var verb = positional[0].ToLowerInvariant();
        var service = positional.Count > 1 ? positional[1] : null;
        switch (verb)
        {
            case "ls":
            case "list":
                PrintList(controller, manifest);
                return 0;
            case "mount":
                {
                    var entry = RequireService(manifest, service);
                    if (entry is null) return 1;
                    var paths = new Dictionary<string, string>(StringComparer.Ordinal);
                    var folders = positional.Skip(2).ToList();
                    for (var i = 0; i < entry.Mounts.Count; i++)
                    {
                        var chosen = i < folders.Count ? folders[i] : controller.SuggestedPath(entry, entry.Mounts[i].Variable);
                        if (!string.IsNullOrWhiteSpace(chosen)) paths[entry.Mounts[i].Variable] = chosen!;
                    }
                    if (entry.Build is not null)
                    {
                        var chosen = build ?? controller.SuggestedPath(entry, entry.Build.Variable);
                        if (!string.IsNullOrWhiteSpace(chosen)) paths[entry.Build.Variable] = chosen!;
                    }
                    return Report(await controller.MountAsync(entry.Service, paths));
                }
            case "unmount":
                {
                    var entry = RequireService(manifest, service);
                    return entry is null ? 1 : Report(await controller.UnmountAsync(entry.Service));
                }
            case "debug":
                {
                    var entry = RequireService(manifest, service);
                    if (entry is null) return 1;
                    var flag = positional.Count > 2 ? positional[2].ToLowerInvariant() : "on";
                    if (flag is not ("on" or "off"))
                    {
                        Console.WriteLine("dev debug <service> on|off");
                        return 1;
                    }
                    return Report(await controller.SetDebugAsync(entry.Service, flag == "on"));
                }
            case "reload":
                {
                    var entry = RequireService(manifest, service);
                    return entry is null ? 1 : Report(await controller.ReloadAsync(entry.Service));
                }
            case "watch":
                return await WatchAsync(controller, positional.Skip(1).ToList(), logger);
            default:
                Console.WriteLine($"Unknown dev command '{verb}'.");
                PrintUsage();
                return 1;
        }
    }

    private static string? ResolveRoot(string? dir, string? project)
    {
        if (!string.IsNullOrWhiteSpace(dir)) return Directory.Exists(dir) ? Path.GetFullPath(dir) : null;
        if (!string.IsNullOrWhiteSpace(project)) return DeploymentMetadataStore.FindDeploymentDirectory(project);
        var fallback = CrossposeEnvironment.OutputDirectory;
        return Directory.Exists(fallback) ? fallback : null;
    }

    private static DevServiceEntry? RequireService(DevManifest manifest, string? service)
    {
        if (string.IsNullOrWhiteSpace(service))
        {
            Console.WriteLine("Name a service. Run 'crosspose dev ls' to list them.");
            return null;
        }
        var entry = manifest.Find(service);
        if (entry is null) Console.WriteLine($"No dev profile for '{service}'. Run 'crosspose dev ls' to list them.");
        return entry;
    }

    [SupportedOSPlatform("windows")]
    private static void PrintList(DevController controller, DevManifest manifest)
    {
        var state = controller.LoadState();
        foreach (var entry in manifest.Services.OrderBy(s => s.Service, StringComparer.OrdinalIgnoreCase))
        {
            var svc = state.Services.GetValueOrDefault(entry.Service);
            var mode = svc?.Enabled == true ? (svc.Debug ? "dev+debug" : "dev") : "off";
            Console.WriteLine($"{entry.Service} ({entry.Os}, workload {entry.Workload}): {mode}, reload {entry.EffectiveAction}");
            foreach (var mount in entry.Mounts)
            {
                Console.WriteLine($"  mount {mount.Target}{(mount.ReadOnly ? " (ro)" : "")} <- {controller.SuggestedPath(entry, mount.Variable) ?? "(no hint)"}");
            }
            if (entry.Build is not null)
            {
                Console.WriteLine($"  build {entry.Build.Dockerfile ?? "Dockerfile"} in {controller.SuggestedPath(entry, entry.Build.Variable) ?? "(no hint)"}");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> WatchAsync(DevController controller, IReadOnlyList<string> services, ILogger logger)
    {
        var state = controller.LoadState();
        var targets = services.Count > 0
            ? services
            : state.Services.Where(s => s.Value.Enabled).Select(s => s.Key).ToList();
        if (targets.Count == 0)
        {
            Console.WriteLine("No services in dev mode. Run 'crosspose dev mount <service>' first.");
            return 1;
        }

        using var watcher = new DevWatcher(controller, logger);
        watcher.Activity += e => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {e.Service}: {e.Message}");
        var started = targets.Count(watcher.Start);
        if (started == 0) return 1;

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.WriteLine("Watching. Press Ctrl+C to stop.");
        try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
        return 0;
    }

    private static int Report(DevActionResult result)
    {
        Console.WriteLine(result.Message);
        return result.Success ? 0 : 1;
    }
}
