using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Crosspose.Dekompose.Core.Services;

namespace Crosspose.Dekompose.Tests.Services;

public class ChartProfilesTests : IDisposable
{
    private const string Graph = """
        profiles:
          core:
            requires: []
          plugins:
            requires: [core]
          app:
            requires: [core, plugins]
          notify:
            requires: [app]
          inventory:
            requires: [notify, plugins]
          full:
            requires: [inventory]
        deprecated:
          paymentportal: Replaced by MTPay.
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "crosspose-tests", Guid.NewGuid().ToString("N"));

    public ChartProfilesTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Resolve_PutsDependenciesBeforeTheProfile()
    {
        var order = ProfileCatalog.Parse(Graph).Resolve(["app"]);
        Assert.Equal(["core", "plugins", "app"], order);
    }

    [Fact]
    public void Resolve_DeduplicatesAcrossRequestedProfiles()
    {
        var order = ProfileCatalog.Parse(Graph).Resolve(["notify", "plugins"]);
        Assert.Equal(["core", "plugins", "app", "notify"], order);
    }

    [Fact]
    public void Resolve_FollowsTransitiveChains()
    {
        var order = ProfileCatalog.Parse(Graph).Resolve(["full"]);
        Assert.Equal(["core", "plugins", "app", "notify", "inventory", "full"], order);
    }

    [Fact]
    public void Resolve_UnknownProfile_ListsAvailableOnes()
    {
        var ex = Assert.Throws<ProfileResolutionException>(() => ProfileCatalog.Parse(Graph).Resolve(["nope"]));
        Assert.Contains("nope", ex.Message);
        Assert.Contains("app", ex.Message);
    }

    [Fact]
    public void Resolve_DeprecatedProfile_ExplainsReplacement()
    {
        var ex = Assert.Throws<ProfileResolutionException>(() => ProfileCatalog.Parse(Graph).Resolve(["paymentportal"]));
        Assert.Contains("deprecated", ex.Message);
        Assert.Contains("MTPay", ex.Message);
    }

    [Fact]
    public void Resolve_Cycle_IsRejected()
    {
        var catalog = ProfileCatalog.Parse("profiles:\n  a:\n    requires: [b]\n  b:\n    requires: [a]\n");
        Assert.Throws<ProfileResolutionException>(() => catalog.Resolve(["a"]));
    }

    [Fact]
    public void Resolve_DependencyOnUnknownProfile_IsRejected()
    {
        var catalog = ProfileCatalog.Parse("profiles:\n  a:\n    requires: [ghost]\n");
        Assert.Throws<ProfileResolutionException>(() => catalog.Resolve(["a"]));
    }

    [Fact]
    public void TryMaterialize_CopiesProfilesFromChartDirectory()
    {
        var chart = Path.Combine(_root, "chart");
        WriteProfiles(Path.Combine(chart, "profiles"));

        var dest = Path.Combine(_root, "out");
        Assert.True(ChartProfiles.TryMaterialize(chart, dest));
        Assert.True(File.Exists(Path.Combine(dest, "profiles.yaml")));
        Assert.True(File.Exists(Path.Combine(dest, "values-core.yaml")));
    }

    [Fact]
    public void TryMaterialize_ExtractsProfilesFromChartArchive()
    {
        var tgz = Path.Combine(_root, "platform-1.0.0.tgz");
        using (var fs = File.Create(tgz))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var tar = new TarWriter(gz))
        {
            AddEntry(tar, "platform/Chart.yaml", "name: platform\nversion: 1.0.0\n");
            AddEntry(tar, "platform/profiles/profiles.yaml", Graph);
            AddEntry(tar, "platform/profiles/values-core.yaml", "core:\n  enabled: true\n");
            AddEntry(tar, "platform/charts/app/profiles/values-app.yaml", "ignored: true\n");
        }

        var dest = Path.Combine(_root, "out");
        Assert.True(ChartProfiles.TryMaterialize(tgz, dest));
        Assert.True(File.Exists(Path.Combine(dest, "profiles.yaml")));
        Assert.True(File.Exists(Path.Combine(dest, "values-core.yaml")));
        Assert.False(File.Exists(Path.Combine(dest, "values-app.yaml")));
    }

    [Fact]
    public void TryMaterialize_ChartWithoutProfiles_ReturnsFalse()
    {
        var chart = Path.Combine(_root, "chart");
        Directory.CreateDirectory(chart);
        Assert.False(ChartProfiles.TryMaterialize(chart, Path.Combine(_root, "out")));
    }

    [Fact]
    public void BuildValuesFiles_LayersNoneThenProfilesThenUserValues()
    {
        var dir = Path.Combine(_root, "profiles");
        WriteProfiles(dir);

        var files = ChartProfiles.BuildValuesFiles(dir, ["app"], ["user.yaml"]);

        Assert.Equal(
            ["values-none.yaml", "values-core.yaml", "values-plugins.yaml", "values-app.yaml", "user.yaml"],
            files.Select(Path.GetFileName));
    }

    [Fact]
    public void BuildValuesFiles_ProfileWithoutValuesFile_Throws()
    {
        var dir = Path.Combine(_root, "profiles");
        WriteProfiles(dir);
        File.Delete(Path.Combine(dir, "values-app.yaml"));

        Assert.Throws<ProfileResolutionException>(() => ChartProfiles.BuildValuesFiles(dir, ["app"], []));
    }

    private static void WriteProfiles(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profiles.yaml"), Graph);
        foreach (var name in new[] { "none", "core", "plugins", "app", "notify", "inventory", "full" })
            File.WriteAllText(Path.Combine(dir, $"values-{name}.yaml"), "{}\n");
    }

    private static void AddEntry(TarWriter tar, string name, string content)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content))
        };
        tar.WriteEntry(entry);
    }
}
