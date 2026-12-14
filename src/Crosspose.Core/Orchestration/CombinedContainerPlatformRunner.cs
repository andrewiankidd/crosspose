using System.Text;
using Crosspose.Core.Diagnostics;

namespace Crosspose.Core.Orchestration;

/// <summary>
/// Aggregates results from multiple container platforms (docker + podman). A null docker runner means
/// Windows containers are disabled and docker is never invoked.
/// </summary>
public sealed class CombinedContainerPlatformRunner : IContainerPlatformRunner
{
    private readonly IContainerPlatformRunner _docker;
    private readonly IContainerPlatformRunner _podman;

    public CombinedContainerPlatformRunner(IContainerPlatformRunner? docker, IContainerPlatformRunner podman)
    {
        _docker = docker ?? DisabledRunner.Instance;
        _podman = podman;
    }

    public string BaseCommand => "combined";

    public Task<ProcessResult> ExecAsync(IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default) =>
        Task.FromException<ProcessResult>(new NotSupportedException("Use specific container methods instead."));

    public async Task<PlatformCommandResult> GetContainersAsync(bool includeAll = true, CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.GetContainersAsync(includeAll, cancellationToken);
        var podmanTask = _podman.GetContainersAsync(includeAll, cancellationToken);
        await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return Merge("containers", dockerTask.Result, podmanTask.Result);
    }

    public async Task<IReadOnlyList<ContainerProcessInfo>> GetContainersDetailedAsync(bool includeAll = true, CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.GetContainersDetailedAsync(includeAll, cancellationToken);
        var podmanTask = _podman.GetContainersDetailedAsync(includeAll, cancellationToken);
        await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return dockerTask.Result
            .Concat(podmanTask.Result)
            .OrderBy(c => NormalizeContainerName(c.Name), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<ProjectContainerGroup>> GetContainersGroupedByProjectAsync(bool includeAll = true, CancellationToken cancellationToken = default)
    {
        var containers = await GetContainersDetailedAsync(includeAll, cancellationToken).ConfigureAwait(false);
        return containers
            .GroupBy(c => NormalizeProject(c.Project))
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProjectContainerGroup(g.Key, g.OrderBy(c => NormalizeContainerName(c.Name), StringComparer.OrdinalIgnoreCase).ToList()))
            .ToList();
    }

    public async Task<IReadOnlyList<ImageInfo>> GetImagesDetailedAsync(CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.GetImagesDetailedAsync(cancellationToken);
        var podmanTask = _podman.GetImagesDetailedAsync(cancellationToken);
        await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return dockerTask.Result.Concat(podmanTask.Result).ToList();
    }

    public async Task<IReadOnlyList<VolumeInfo>> GetVolumesDetailedAsync(CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.GetVolumesDetailedAsync(cancellationToken);
        var podmanTask = _podman.GetVolumesDetailedAsync(cancellationToken);
        await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return dockerTask.Result.Concat(podmanTask.Result).ToList();
    }

    public async Task<PlatformCommandResult> GetImagesAsync(CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.GetImagesAsync(cancellationToken);
        var podmanTask = _podman.GetImagesAsync(cancellationToken);
        await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return Merge("images", dockerTask.Result, podmanTask.Result);
    }

    public async Task<PlatformCommandResult> GetVolumesAsync(CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.GetVolumesAsync(cancellationToken);
        var podmanTask = _podman.GetVolumesAsync(cancellationToken);
        await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return Merge("volumes", dockerTask.Result, podmanTask.Result);
    }

    public Task<bool> StartContainerAsync(string id, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.StartContainerAsync(actualId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> StopContainerAsync(string id, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.StopContainerAsync(actualId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> RemoveContainerAsync(string id, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.RemoveContainerAsync(actualId, cancellationToken)
            : Task.FromResult(false);

    public async Task<bool> LoginAsync(string registry, string username, string password, CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.LoginAsync(registry, username, password, cancellationToken);
        var podmanTask = _podman.LoginAsync(registry, username, password, cancellationToken);
        var results = await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return results.Any(r => r);
    }

    public Task<bool> RemoveImageAsync(string id, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.RemoveImageAsync(actualId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> RemoveVolumeAsync(string name, CancellationToken cancellationToken = default) =>
        TryResolveRunner(name, out var runner, out var actualName)
            ? runner!.RemoveVolumeAsync(actualName, cancellationToken)
            : Task.FromResult(false);

    public async Task<bool> PruneImagesAsync(CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.PruneImagesAsync(cancellationToken);
        var podmanTask = _podman.PruneImagesAsync(cancellationToken);
        var results = await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return results.All(r => r);
    }

    public async Task<bool> PruneVolumesAsync(CancellationToken cancellationToken = default)
    {
        var dockerTask = _docker.PruneVolumesAsync(cancellationToken);
        var podmanTask = _podman.PruneVolumesAsync(cancellationToken);
        var results = await Task.WhenAll(dockerTask, podmanTask).ConfigureAwait(false);
        return results.All(r => r);
    }

    public Task<ContainerInspectResult?> InspectContainerAsync(string id, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.InspectContainerAsync(actualId, cancellationToken)
            : Task.FromResult<ContainerInspectResult?>(null);

    public Task<ContainerStatsResult?> GetContainerStatsAsync(string id, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.GetContainerStatsAsync(actualId, cancellationToken)
            : Task.FromResult<ContainerStatsResult?>(null);

    public Task<ProcessResult> ExecInContainerAsync(string id, string commandLine, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.ExecInContainerAsync(actualId, commandLine, cancellationToken)
            : Task.FromResult(new ProcessResult(-1, string.Empty, "Unknown platform."));

    public Task<ProcessResult> GetContainerLogsAsync(string id, int tail = 500, bool timestamps = false, CancellationToken cancellationToken = default) =>
        TryResolveRunner(id, out var runner, out var actualId)
            ? runner!.GetContainerLogsAsync(actualId, tail, timestamps, cancellationToken)
            : Task.FromResult(new ProcessResult(-1, string.Empty, "Unknown platform."));

    private static PlatformCommandResult Merge(string header, PlatformCommandResult docker, PlatformCommandResult podman)
    {
        var sb = new StringBuilder();
        var stderr = new StringBuilder();

        sb.AppendLine($"=== {header} (docker) ===");
        sb.AppendLine(string.IsNullOrWhiteSpace(docker.Result.StandardOutput) ? "(no output)" : docker.Result.StandardOutput.TrimEnd());
        if (!docker.Result.IsSuccess && !string.IsNullOrWhiteSpace(docker.Result.StandardError))
        {
            stderr.AppendLine("Docker error:");
            stderr.AppendLine(docker.Result.StandardError.TrimEnd());
        }

        sb.AppendLine();
        sb.AppendLine($"=== {header} (podman) ===");
        sb.AppendLine(string.IsNullOrWhiteSpace(podman.Result.StandardOutput) ? "(no output)" : podman.Result.StandardOutput.TrimEnd());
        var podmanErrorText = podman.Result.StandardError?.TrimEnd() ?? string.Empty;
        if (!podman.Result.IsSuccess && !string.IsNullOrWhiteSpace(podmanErrorText))
        {
            if (stderr.Length > 0) stderr.AppendLine();
            stderr.AppendLine("Podman error:");
            stderr.AppendLine(podmanErrorText);
        }

        var anyError = !docker.Result.IsSuccess || !podman.Result.IsSuccess;
        var exitCode = anyError
            ? (docker.Result.IsSuccess ? podman.Result.ExitCode : docker.Result.ExitCode != 0 ? docker.Result.ExitCode : 1)
            : 0;

        var merged = new ProcessResult(exitCode, sb.ToString().TrimEnd(), stderr.ToString().TrimEnd());
        return new PlatformCommandResult("combined", merged);
    }

    private bool TryResolveRunner(string qualifiedId, out IContainerPlatformRunner? runner, out string actualId)
    {
        runner = null;
        actualId = string.Empty;
        if (string.IsNullOrWhiteSpace(qualifiedId)) return false;

        var parts = qualifiedId.Split(':', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
        {
            return false;
        }

        var platform = parts[0];
        actualId = parts[1];
        if (string.Equals(platform, "docker", StringComparison.OrdinalIgnoreCase))
        {
            runner = _docker;
            return true;
        }

        if (platform.Contains("podman", StringComparison.OrdinalIgnoreCase))
        {
            runner = _podman;
            return true;
        }

        return false;
    }

    private static string NormalizeProject(string? project) =>
        string.IsNullOrWhiteSpace(project) ? string.Empty : project;

    private static string NormalizeContainerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        return name.Replace('_', '-');
    }

    public sealed record ProjectContainerGroup(string Project, IReadOnlyList<ContainerProcessInfo> Containers);

    private sealed class DisabledRunner : IContainerPlatformRunner
    {
        public static readonly DisabledRunner Instance = new();
        private static readonly ProcessResult Empty = new(0, string.Empty, string.Empty);
        private static PlatformCommandResult Ok() => new("docker", Empty);

        public string BaseCommand => "docker-disabled";
        public Task<ProcessResult> ExecAsync(IEnumerable<string> args, IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default) => Task.FromResult(Empty);
        public Task<PlatformCommandResult> GetContainersAsync(bool includeAll = true, CancellationToken cancellationToken = default) => Task.FromResult(Ok());
        public Task<PlatformCommandResult> GetImagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Ok());
        public Task<PlatformCommandResult> GetVolumesAsync(CancellationToken cancellationToken = default) => Task.FromResult(Ok());
        public Task<IReadOnlyList<ContainerProcessInfo>> GetContainersDetailedAsync(bool includeAll = true, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ContainerProcessInfo>>(Array.Empty<ContainerProcessInfo>());
        public Task<IReadOnlyList<ImageInfo>> GetImagesDetailedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ImageInfo>>(Array.Empty<ImageInfo>());
        public Task<IReadOnlyList<VolumeInfo>> GetVolumesDetailedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<VolumeInfo>>(Array.Empty<VolumeInfo>());
        public Task<bool> StartContainerAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> StopContainerAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> RemoveContainerAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> LoginAsync(string registry, string username, string password, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> RemoveImageAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> RemoveVolumeAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> PruneImagesAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> PruneVolumesAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<ContainerInspectResult?> InspectContainerAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<ContainerInspectResult?>(null);
        public Task<ContainerStatsResult?> GetContainerStatsAsync(string id, CancellationToken cancellationToken = default) => Task.FromResult<ContainerStatsResult?>(null);
        public Task<ProcessResult> ExecInContainerAsync(string id, string commandLine, CancellationToken cancellationToken = default) => Task.FromResult(new ProcessResult(-1, string.Empty, "Docker is disabled."));
        public Task<ProcessResult> GetContainerLogsAsync(string id, int tail = 500, bool timestamps = false, CancellationToken cancellationToken = default) => Task.FromResult(new ProcessResult(-1, string.Empty, "Docker is disabled."));
    }
}
