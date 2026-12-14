namespace Crosspose.Core.Configuration;

[Flags]
public enum ContainerPlatforms
{
    None = 0,
    Linux = 1,
    Windows = 2,
    Both = Linux | Windows
}

public static class ContainerPlatformSettings
{
    /// <summary>
    /// Maps the <c>platforms</c> config value to flags. A missing key (<c>null</c>) means an install that
    /// predates the setting, which keeps both platforms; a present but empty or unrecognised list means Linux.
    /// </summary>
    public static ContainerPlatforms Resolve(IEnumerable<string>? configured)
    {
        if (configured is null) return ContainerPlatforms.Both;

        var result = ContainerPlatforms.None;
        foreach (var value in configured)
        {
            if (string.Equals(value, "linux", StringComparison.OrdinalIgnoreCase)) result |= ContainerPlatforms.Linux;
            else if (string.Equals(value, "windows", StringComparison.OrdinalIgnoreCase)) result |= ContainerPlatforms.Windows;
        }

        return result == ContainerPlatforms.None ? ContainerPlatforms.Linux : result;
    }
}

public sealed record PlatformGateResult(bool Allowed, IReadOnlyList<string> WindowsWorkloads);

public static class PlatformGate
{
    public static PlatformGateResult Check(ContainerPlatforms enabled, IReadOnlyCollection<string> windowsWorkloads)
    {
        var allowed = windowsWorkloads.Count == 0 || enabled.HasFlag(ContainerPlatforms.Windows);
        return new PlatformGateResult(allowed, windowsWorkloads.ToList());
    }
}
