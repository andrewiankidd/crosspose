using System.Text.RegularExpressions;

namespace Crosspose.Core.Orchestration;

public sealed record PortHolder(int Port, string Service, string Holder)
{
    public override string ToString() => $"Port {Port} ({Service}) is taken by {Holder}. Stop it, then choose Up again.";
}

internal static class HostPortHolders
{
    private static readonly Regex DockerPort = new(@":(\d+)->", RegexOptions.Compiled);
    private static readonly Regex PodmanPort = new(@"^(\d+):\d+", RegexOptions.Compiled);
    private static readonly Regex NetstatListen = new(@"^\s*TCP\s+\S+:(\d+)\s+\S+\s+LISTENING\s+(\d+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Host ports in a container's Ports text: docker's "0.0.0.0:80->80/tcp" or crosspose's podman "80:80".</summary>
    public static IEnumerable<int> PublishedPorts(string? ports)
    {
        if (string.IsNullOrWhiteSpace(ports)) yield break;
        foreach (var entry in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = entry.Contains("->") ? DockerPort.Match(entry) : PodmanPort.Match(entry);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var port)) yield return port;
        }
    }

    public static HashSet<int> OwnPorts(IEnumerable<ContainerProcessInfo> running, string projectName) =>
        running.Where(c => string.Equals(c.Project, projectName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => PublishedPorts(c.Ports)).ToHashSet();

    public static List<PortHolder> FromContainers(IReadOnlyList<ComposeEndpoint> wanted, IEnumerable<ContainerProcessInfo> running, string projectName)
    {
        var result = new List<PortHolder>();
        foreach (var c in running.Where(c => c.IsRunning && !string.Equals(c.Project, projectName, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var port in PublishedPorts(c.Ports))
            {
                var e = wanted.FirstOrDefault(w => w.HostPort == port);
                if (e is null || result.Any(r => r.Port == port)) continue;
                var project = string.IsNullOrWhiteSpace(c.Project) ? string.Empty : $" of project {c.Project}";
                result.Add(new PortHolder(port, e.Service, $"{c.Platform} container {c.Name}{project}"));
            }
        }
        return result;
    }

    /// <summary>Listening port to owning pid from "netstat -ano -p TCP".</summary>
    public static Dictionary<int, int> ParseNetstat(string output)
    {
        var result = new Dictionary<int, int>();
        foreach (var line in output.Split('\n'))
        {
            var m = NetstatListen.Match(line.TrimEnd('\r'));
            if (m.Success && int.TryParse(m.Groups[1].Value, out var port) && int.TryParse(m.Groups[2].Value, out var pid))
                result.TryAdd(port, pid);
        }
        return result;
    }

    /// <summary>Image name from "tasklist /FO CSV /NH": "name.exe","1234",...</summary>
    public static string? ParseTasklistName(string output)
    {
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith('"'));
        if (line is null) return null;
        var end = line.IndexOf('"', 1);
        return end > 1 ? line[1..end] : null;
    }
}
