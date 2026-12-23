using System.Text;
using System.Text.Json.Nodes;
using Crosspose.Doctor.Core.Checks;

namespace Crosspose.Doctor.Tests;

public class PodmanAuthPersistCheckTests
{
    private const string Runtime = """{"auths":{"registry.example.com":{"auth":"dXNlcjpzZWNyZXQ="},"other.example.org":{"auth":"b3RoZXI6eA=="}}}""";

    [Fact]
    public void Merge_AddsRuntimeOnlyRegistriesAndKeepsTheRestOfThePersistentFile()
    {
        var persistent = """{"auths":{"other.example.org":{"auth":"b3RoZXI6eA=="}},"credHelpers":{"x.example.net":"helper"}}""";

        var (merged, registries) = PodmanAuthPersistCheck.Merge(Runtime, persistent);

        Assert.Equal(["registry.example.com"], registries);
        var doc = JsonNode.Parse(merged!)!;
        Assert.Equal("dXNlcjpzZWNyZXQ=", (string?)doc["auths"]!["registry.example.com"]!["auth"]);
        Assert.Equal("b3RoZXI6eA==", (string?)doc["auths"]!["other.example.org"]!["auth"]);
        Assert.Equal("helper", (string?)doc["credHelpers"]!["x.example.net"]);
    }

    [Fact]
    public void Merge_UpdatesAChangedSignInAndCreatesTheFileWhenMissing()
    {
        var (_, changed) = PodmanAuthPersistCheck.Merge(Runtime, """{"auths":{"registry.example.com":{"auth":"b2xkOm9sZA=="},"other.example.org":{"auth":"b3RoZXI6eA=="}}}""");
        Assert.Equal(["registry.example.com"], changed);

        var (created, all) = PodmanAuthPersistCheck.Merge(Runtime, null);
        Assert.Equal(2, all.Count);
        Assert.NotNull(JsonNode.Parse(created!)!["auths"]!["other.example.org"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("""{"auths":{}}""")]
    [InlineData("not json")]
    public void Merge_HasNothingToDoWithoutRuntimeSignIns(string? runtime)
    {
        var (merged, registries) = PodmanAuthPersistCheck.Merge(runtime, """{"auths":{"a.example.com":{"auth":"eDp5"}}}""");

        Assert.Null(merged);
        Assert.Empty(registries);
    }

    [Fact]
    public void Merge_HasNothingToDoWhenThePersistentFileAlreadyMatches()
    {
        var (merged, registries) = PodmanAuthPersistCheck.Merge(Runtime, Runtime);

        Assert.Null(merged);
        Assert.Empty(registries);
    }

    [Fact]
    public void MergeAll_FoldsEveryRuntimeFileAndNamesEachRegistryOnce()
    {
        var second = """{"auths":{"registry.example.com":{"auth":"dXNlcjpzZWNyZXQ="},"third.example.io":{"auth":"eDp6"}}}""";

        var (merged, registries) = PodmanAuthPersistCheck.MergeAll([null, Runtime, second], null);

        Assert.Equal(["registry.example.com", "other.example.org", "third.example.io"], registries);
        Assert.Equal(3, JsonNode.Parse(merged!)!["auths"]!.AsObject().Count);
        Assert.Null(PodmanAuthPersistCheck.MergeAll([null, null], Runtime).Merged);
    }

    [Fact]
    public void WriteScript_CarriesTheFileBase64InAHereDocWithOwnerOnlyPermissions()
    {
        var script = PodmanAuthPersistCheck.WriteScript(Runtime);

        Assert.DoesNotContain("dXNlcjpzZWNyZXQ=", script);
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(Runtime)), script);
        Assert.Contains("umask 077", script);
        Assert.Contains("<<'CROSSPOSE_AUTH'", script);
        Assert.DoesNotContain("\r", script);
    }

    [Fact]
    public void MergeInto_DockerConfig_AddsSignInsAndKeepsOtherKeys()
    {
        var docker = """{"auths":{"mine.example.net":{"auth":"bWU6eA=="}},"credHelpers":{"x.example.com":"pass"},"psFormat":"table"}""";

        var (merged, registries) = PodmanAuthPersistCheck.MergeInto(PodmanAuthPersistCheck.DockerConfigSources([Runtime], null, null), docker);

        Assert.Equal(["registry.example.com", "other.example.org"], registries);
        var doc = JsonNode.Parse(merged!)!;
        Assert.Equal(3, doc["auths"]!.AsObject().Count);
        Assert.Equal("pass", (string?)doc["credHelpers"]!["x.example.com"]);
        Assert.Equal("table", (string?)doc["psFormat"]);
    }

    [Fact]
    public void MergeInto_SourcesThatDisagree_TheNewestWinsAndASecondPassChangesNothing()
    {
        var persistent = """{"auths":{"registry.example.com":{"auth":"b2xkOm9sZA=="}}}""";
        var sources = PodmanAuthPersistCheck.DockerConfigSources([Runtime], persistent, null).ToList();

        var (merged, _) = PodmanAuthPersistCheck.MergeInto(sources, null);
        Assert.Equal("dXNlcjpzZWNyZXQ=", (string?)JsonNode.Parse(merged!)!["auths"]!["registry.example.com"]!["auth"]);

        var (again, registries) = PodmanAuthPersistCheck.MergeInto(sources, merged);
        Assert.Null(again);
        Assert.Empty(registries);
    }

    [Fact]
    public void DockerConfigSources_PutsRegistryAuthFileLast()
    {
        var sources = PodmanAuthPersistCheck.DockerConfigSources(["rt"], "pf", "ra").ToList();
        Assert.Equal(["pf", "rt", "ra"], sources);
    }

    [Fact]
    public void WriteScript_ToDockerConfig_TargetsDockerConfigDir()
    {
        var script = PodmanAuthPersistCheck.WriteScript(Runtime, PodmanAuthPersistCheck.DockerConfigPath);

        Assert.StartsWith("pf=\"${DOCKER_CONFIG:-$HOME/.docker}/config.json\"\n", script);
        Assert.Contains("umask 077", script);
        Assert.DoesNotContain("dXNlcjpzZWNyZXQ=", script);
    }
}
