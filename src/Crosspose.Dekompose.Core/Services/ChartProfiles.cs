using System.Formats.Tar;
using System.IO.Compression;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Crosspose.Dekompose.Core.Services;

public sealed class ProfileResolutionException(string message) : Exception(message);

/// <summary>The dependency graph from a chart's profiles/profiles.yaml.</summary>
public sealed class ProfileCatalog
{
    private readonly Dictionary<string, string[]> _requires;
    private readonly Dictionary<string, string> _deprecated;

    private ProfileCatalog(Dictionary<string, string[]> requires, Dictionary<string, string> deprecated)
    {
        _requires = requires;
        _deprecated = deprecated;
    }

    public static ProfileCatalog Parse(string yaml)
    {
        var doc = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build()
            .Deserialize<CatalogDocument>(yaml) ?? new CatalogDocument();

        var requires = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in doc.Profiles ?? [])
            requires[name] = entry?.Requires?.ToArray() ?? [];

        return new ProfileCatalog(requires, new Dictionary<string, string>(doc.Deprecated ?? [], StringComparer.OrdinalIgnoreCase));
    }

    public IReadOnlyCollection<string> Names => _requires.Keys;

    /// <summary>Expands the requested profiles into dependency-first order without duplicates.</summary>
    public IReadOnlyList<string> Resolve(IEnumerable<string> requested)
    {
        var ordered = new List<string>();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in requested)
            Visit(name, [], done, ordered);
        return ordered;
    }

    private void Visit(string name, List<string> path, HashSet<string> done, List<string> ordered)
    {
        if (_deprecated.TryGetValue(name, out var reason))
            throw new ProfileResolutionException($"Profile '{name}' is deprecated: {reason}");
        if (!_requires.TryGetValue(name, out var deps))
            throw new ProfileResolutionException($"Unknown profile '{name}'. Available: {string.Join(", ", _requires.Keys.Order())}.");
        if (done.Contains(name))
            return;
        if (path.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new ProfileResolutionException($"Profile dependency cycle: {string.Join(" -> ", path.Append(name))}.");

        path.Add(name);
        foreach (var dep in deps)
            Visit(dep, path, done, ordered);
        path.RemoveAt(path.Count - 1);

        done.Add(name);
        ordered.Add(name);
    }

    private sealed class CatalogDocument
    {
        public Dictionary<string, ProfileEntry?>? Profiles { get; set; }
        public Dictionary<string, string>? Deprecated { get; set; }
    }

    private sealed class ProfileEntry
    {
        public List<string>? Requires { get; set; }
    }
}

public static class ChartProfiles
{
    public const string CatalogFileName = "profiles.yaml";
    public const string BaseProfile = "none";

    /// <summary>Copies the chart's profiles/ folder (from a chart directory or a packaged .tgz) into <paramref name="destination"/>.</summary>
    public static bool TryMaterialize(string chartPath, string destination)
    {
        if (Directory.Exists(chartPath))
        {
            var source = Path.Combine(chartPath, "profiles");
            if (!File.Exists(Path.Combine(source, CatalogFileName)))
                return false;

            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            return true;
        }

        if (File.Exists(chartPath) && chartPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            return TryExtractFromArchive(chartPath, destination);

        return false;
    }

    /// <summary>Returns the values files to pass to helm, in order: the all-off base, each resolved profile, then the caller's own files.</summary>
    public static IReadOnlyList<string> BuildValuesFiles(string profilesDirectory, IEnumerable<string> requested, IEnumerable<string> userValues)
    {
        var catalog = ProfileCatalog.Parse(File.ReadAllText(Path.Combine(profilesDirectory, CatalogFileName)));
        var files = new List<string>();
        foreach (var name in new[] { BaseProfile }.Concat(catalog.Resolve(requested)))
        {
            var path = Path.Combine(profilesDirectory, $"values-{name}.yaml");
            if (!File.Exists(path))
                throw new ProfileResolutionException($"Profile '{name}' has no values-{name}.yaml in the chart.");
            files.Add(path);
        }

        files.AddRange(userValues);
        return files;
    }

    private static bool TryExtractFromArchive(string archivePath, string destination)
    {
        var found = false;
        using var fs = File.OpenRead(archivePath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) != null)
        {
            var parts = entry.Name.Replace('\\', '/').Trim('/').Split('/');
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                parts.Length != 3 || parts[1] != "profiles" || entry.DataStream is null)
                continue;

            Directory.CreateDirectory(destination);
            using var output = File.Create(Path.Combine(destination, parts[2]));
            entry.DataStream.CopyTo(output);
            found = found || parts[2] == CatalogFileName;
        }

        return found;
    }
}
