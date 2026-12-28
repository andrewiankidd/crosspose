using System.Security.Cryptography.X509Certificates;
using Crosspose.Core.Bundles;

namespace Crosspose.Core.Tests.Bundles;

public class BundleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cp-bundle-" + Guid.NewGuid().ToString("N"));

    public BundleTests() => Directory.CreateDirectory(Path.Combine(_root, "compose"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private const string Yaml = """
        name: demo-stack
        compose: compose
        registries: [example.azurecr.io]
        secrets:
          - file: secrets/ids.pfx
            generate: self-signed-pfx
            passwordEnv: IDS_CERT_PASSWORD
          - file: secrets/flags.split
            generate: text
            value: "# local feature flags"
          - env: DB_PASSWORD
            generate: password
            length: 20
        hooks:
          postUp:
            - name: Seed
              run: scripts/seed.ps1
              args: [-Step, PostUp]
              timeoutMinutes: 45
        """;

    private BundleManifest Write()
    {
        File.WriteAllText(Path.Combine(_root, BundleManifest.FileName), Yaml);
        return BundleManifest.Load(_root)!;
    }

    [Fact]
    public void Parse_ReadsEverySection()
    {
        var m = Write();
        Assert.Equal("demo-stack", m.Name);
        Assert.Equal(Path.Combine(_root, "compose"), m.ComposeDirectory);
        Assert.Equal(new[] { "example.azurecr.io" }, m.Registries);
        Assert.Equal(3, m.Secrets.Count);
        Assert.Equal("self-signed-pfx", m.Secrets[0].Generate);
        Assert.Equal(20, m.Secrets[2].Length);
        var hook = Assert.Single(m.Hooks.PostUp);
        Assert.Equal(new[] { "-Step", "PostUp" }, hook.Args);
        Assert.Equal(45, hook.TimeoutMinutes);
    }

    [Fact]
    public void FindRoot_LooksUpFromAToolFolder()
    {
        Write();
        var gui = Directory.CreateDirectory(Path.Combine(_root, "crosspose", "gui")).FullName;
        Assert.Equal(Path.GetFullPath(_root), BundleManifest.FindRoot(gui));
        Assert.Null(BundleManifest.FindRoot(Path.GetTempPath(), 0));
    }

    [Fact]
    public void WriteTo_GeneratesOnceAndWritesFilesAndEnv()
    {
        var m = Write();
        var deploy1 = Directory.CreateDirectory(Path.Combine(_root, "d1")).FullName;
        var deploy2 = Directory.CreateDirectory(Path.Combine(_root, "d2")).FullName;

        var env1 = BundleSecrets.WriteTo(m, deploy1);
        var env2 = BundleSecrets.WriteTo(m, deploy2);

        Assert.Equal(env1["DB_PASSWORD"], env2["DB_PASSWORD"]);
        Assert.Equal(20, env1["DB_PASSWORD"].Length);
        Assert.Equal("# local feature flags", File.ReadAllText(Path.Combine(deploy1, "secrets", "flags.split")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(deploy1, "secrets", "ids.pfx")), File.ReadAllBytes(Path.Combine(deploy2, "secrets", "ids.pfx")));
        using var cert = X509CertificateLoader.LoadPkcs12(File.ReadAllBytes(Path.Combine(deploy1, "secrets", "ids.pfx")), env1["IDS_CERT_PASSWORD"]);
        Assert.Equal("CN=localhost", cert.Subject);
        var dotEnv = File.ReadAllText(Path.Combine(deploy1, ".env"));
        Assert.Contains($"DB_PASSWORD={env1["DB_PASSWORD"]}\n", dotEnv);
        Assert.Contains("IDS_CERT_PASSWORD=", dotEnv);
    }

    [Fact]
    public void WriteTo_RefusesAPathOutsideTheDeployment()
    {
        File.WriteAllText(Path.Combine(_root, BundleManifest.FileName), "secrets:\n  - file: ../escape.txt\n    generate: text\n");
        var m = BundleManifest.Load(_root)!;
        Assert.Throws<InvalidOperationException>(() => BundleSecrets.WriteTo(m, _root));
    }

    [Fact]
    public void Password_HasEveryCharacterClass()
    {
        var p = BundleSecrets.Password(16);
        Assert.Equal(16, p.Length);
        Assert.Contains(p, char.IsUpper);
        Assert.Contains(p, char.IsLower);
        Assert.Contains(p, char.IsDigit);
        Assert.Contains(p, c => "_-.".Contains(c));
    }

    [Theory]
    [InlineData(@"C:\b\scripts\x.sh", "/mnt/c/b/scripts/x.sh")]
    [InlineData(@"D:\x", "/mnt/d/x")]
    public void ToWslPath_MapsDrives(string win, string wsl)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(wsl, BundleRunner.ToWslPath(win));
    }
}
