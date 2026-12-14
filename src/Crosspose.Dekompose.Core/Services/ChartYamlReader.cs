namespace Crosspose.Dekompose.Core.Services;

public static class ChartYamlReader
{
    /// <summary>Reads the chart's own top-level name and version, ignoring the same keys nested under dependencies.</summary>
    public static bool TryParse(IEnumerable<string> lines, out string name, out string version)
    {
        string? foundName = null;
        string? foundVersion = null;
        foreach (var line in lines)
        {
            if (foundName is null && line.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                foundName = line.Split(':', 2)[1].Trim();
            else if (foundVersion is null && line.StartsWith("version:", StringComparison.OrdinalIgnoreCase))
                foundVersion = line.Split(':', 2)[1].Trim();
        }

        name = foundName ?? string.Empty;
        version = foundVersion ?? string.Empty;
        return !string.IsNullOrWhiteSpace(foundName) && !string.IsNullOrWhiteSpace(foundVersion);
    }
}
