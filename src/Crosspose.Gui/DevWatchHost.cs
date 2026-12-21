using System.Runtime.Versioning;
using Crosspose.Core.Dev;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Gui;

/// <summary>One dev watcher per deployment for the whole app, so watching survives closing the details window.</summary>
[SupportedOSPlatform("windows")]
internal static class DevWatchHost
{
    private static readonly Dictionary<string, (DevController Controller, DevWatcher Watcher)> Hosts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<DevWatchEvent> Recent = new();
    private static readonly object Gate = new();

    public static event Action<DevWatchEvent>? Activity;

    public static DevController ControllerFor(string root, ComposeOrchestrator orchestrator, ILogger logger, string? project)
    {
        lock (Gate)
        {
            if (!Hosts.TryGetValue(root, out var host))
            {
                var controller = new DevController(root, orchestrator, new ProcessRunner(logger), logger, project);
                var watcher = new DevWatcher(controller, logger);
                watcher.Activity += OnActivity;
                host = (controller, watcher);
                Hosts[root] = host;
            }
            return host.Controller;
        }
    }

    public static DevWatcher WatcherFor(string root)
    {
        lock (Gate) return Hosts[root].Watcher;
    }

    public static IReadOnlyList<DevWatchEvent> RecentFor(string service)
    {
        lock (Gate) return Recent.Where(e => e.Service.Equals(service, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static void Record(DevWatchEvent e) => OnActivity(e);

    public static void StopAll()
    {
        lock (Gate)
        {
            foreach (var host in Hosts.Values) host.Watcher.Dispose();
            Hosts.Clear();
        }
    }

    private static void OnActivity(DevWatchEvent e)
    {
        var stamped = e with { Message = $"[{DateTime.Now:HH:mm:ss}] {e.Message}" };
        lock (Gate)
        {
            Recent.Add(stamped);
            if (Recent.Count > 500) Recent.RemoveRange(0, Recent.Count - 500);
        }
        Activity?.Invoke(stamped);
    }
}
