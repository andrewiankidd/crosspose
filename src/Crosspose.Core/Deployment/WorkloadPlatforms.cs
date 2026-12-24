using System.IO.Compression;
using Crosspose.Core.Configuration;

namespace Crosspose.Core.Deployment;

/// <summary>
/// Works out which container platforms the user's workloads need from the compose files themselves:
/// every deployed project plus the newest dekompose output (the bundle about to be deployed).
/// </summary>
public static class WorkloadPlatforms
{
    /// <summary>A Kubernetes bundle runs on minikube, which runs on Podman in the distro, so the Linux checks apply too.</summary>
    public const ContainerPlatforms KubernetesPlatforms = ContainerPlatforms.Linux | ContainerPlatforms.Kubernetes;

    public static ContainerPlatforms Detect(string deploymentRoot, string dekomposeOutputRoot)
        => FromDeployments(deploymentRoot) | FromNewestOutput(dekomposeOutputRoot);

    /// <summary>Platforms used by the projects deployed under <paramref name="deploymentRoot"/>; None when nothing is deployed.</summary>
    public static ContainerPlatforms FromDeployments(string deploymentRoot)
    {
        if (!Directory.Exists(deploymentRoot)) return ContainerPlatforms.None;
        var result = ContainerPlatforms.None;
        foreach (var dir in Directory.EnumerateDirectories(deploymentRoot))
        {
            result |= FromFileNames(Directory.EnumerateFiles(dir, "docker-compose.*.yml").Select(Path.GetFileName));
            if (Kubernetes.KubernetesBundle.IsBundle(dir)) result |= KubernetesPlatforms;
        }
        return result;
    }

    /// <summary>Platforms used by the most recently written dekompose output (folder or zip); None when there is none.</summary>
    public static ContainerPlatforms FromNewestOutput(string outputRoot)
    {
        if (!Directory.Exists(outputRoot)) return ContainerPlatforms.None;
        var newest = new DirectoryInfo(outputRoot).EnumerateFileSystemInfos()
            .Where(i => i is DirectoryInfo || string.Equals(i.Extension, ".zip", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.LastWriteTimeUtc)
            .FirstOrDefault();
        if (newest is null) return ContainerPlatforms.None;
        if (newest is DirectoryInfo d)
            return FromFileNames(Directory.EnumerateFiles(d.FullName, "*.yml", SearchOption.AllDirectories).Select(Path.GetFileName));
        try
        {
            using var zip = ZipFile.OpenRead(newest.FullName);
            return FromFileNames(zip.Entries.Select(e => e.Name));
        }
        catch (InvalidDataException)
        {
            return ContainerPlatforms.None;
        }
    }

    /// <summary>Classifies compose file names like <c>docker-compose.&lt;workload&gt;.&lt;os&gt;.yml</c>; "win*" is Windows, anything else (linux, infra) is Linux. A Kubernetes bundle manifest adds Kubernetes.</summary>
    public static ContainerPlatforms FromFileNames(IEnumerable<string?> fileNames)
    {
        var result = ContainerPlatforms.None;
        foreach (var name in fileNames)
        {
            if (string.Equals(name, Kubernetes.KubernetesBundle.ManifestFileName, StringComparison.OrdinalIgnoreCase))
            {
                result |= KubernetesPlatforms;
                continue;
            }
            if (name is null || !name.StartsWith("docker-compose.", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = Path.GetFileNameWithoutExtension(name).Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            result |= parts[^1].StartsWith("win", StringComparison.OrdinalIgnoreCase) ? ContainerPlatforms.Windows : ContainerPlatforms.Linux;
        }
        return result;
    }
}
