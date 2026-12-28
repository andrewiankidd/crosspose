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

    [Theory]
    [InlineData(@"C:\b\scripts\x.sh", "/mnt/c/b/scripts/x.sh")]
    [InlineData(@"D:\x", "/mnt/d/x")]
    public void ToWslPath_MapsDrives(string win, string wsl)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(wsl, BundleRunner.ToWslPath(win));
    }
    [Fact]
    public void Deploy_IsOptionalAndParsed()
    {
        Assert.Null(Write().Deploy);
        File.WriteAllText(Path.Combine(_root, BundleManifest.FileName), """
            name: review-stack
            deploy:
              run: start.ps1
              args: [-NonInteractive, -Step, "Seed,Up"]
              shell: pwsh
              timeoutMinutes: 90
            """);
        var d = BundleManifest.Load(_root)!.Deploy!;
        Assert.Equal("start.ps1", d.Run);
        Assert.Equal(new[] { "-NonInteractive", "-Step", "Seed,Up" }, d.Args);
        Assert.Equal(90, d.TimeoutMinutes);
    }

    [Fact]
    public void Password_IsAtLeastTwentyWithEveryClass()
    {
        var p = BundleSecrets.Password(8);
        Assert.True(p.Length >= 20);
        Assert.Contains(p, char.IsUpper);
        Assert.Contains(p, char.IsLower);
        Assert.Contains(p, char.IsDigit);
        Assert.Contains(p, c => "_-.".Contains(c));
    }

    [Fact]
    public void Mask_HidesSecretValues()
    {
        var env = new Dictionary<string, string> { ["DB_PASSWORD"] = "Sup3r_Secret.Value" };
        Assert.Equal("login with *** ok", BundleRunner.Mask("login with Sup3r_Secret.Value ok", env));
    }

    [Fact]
    public void FileSecret_ShippedInTheBundleWins()
    {
        var m = Write();
        var shipped = Path.Combine(_root, "compose", "secrets", "ids.pfx");
        Directory.CreateDirectory(Path.GetDirectoryName(shipped)!);
        File.WriteAllText(shipped, "shipped");
        var deployment = Directory.CreateDirectory(Path.Combine(_root, "deployment")).FullName;
        Directory.CreateDirectory(Path.Combine(deployment, "secrets"));
        File.Copy(shipped, Path.Combine(deployment, "secrets", "ids.pfx"));

        BundleSecrets.WriteTo(m, deployment);

        Assert.Equal("shipped", File.ReadAllText(Path.Combine(deployment, "secrets", "ids.pfx")));
        Assert.False(File.Exists(Path.Combine(BundleSecrets.StateDirectory(m), "files", "secrets", "ids.pfx")));
    }

    [Fact]
    public async Task Deploy_RunsTheScriptWithTheBundleEnvironment()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_root, "start.ps1"), "if ($env:DB_PASSWORD -ne 'abcdEFGH1234_') { exit 7 }; exit 0");
        File.WriteAllText(Path.Combine(_root, BundleManifest.FileName), "name: x\ndeploy:\n  run: start.ps1\n  shell: powershell\n");
        var m = BundleManifest.Load(_root)!;
        var runner = new Crosspose.Core.Diagnostics.ProcessRunner(Microsoft.Extensions.Logging.Abstractions.NullLogger<Crosspose.Core.Diagnostics.ProcessRunner>.Instance);
        var env = new Dictionary<string, string> { ["DB_PASSWORD"] = "abcdEFGH1234_" };

        var r = await BundleRunner.RunDeployAsync(m, env, runner, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        Assert.True(r.Succeeded, $"exit {r.ExitCode}");
        Assert.Equal("deploy", r.Name);
    }
    [Fact]
    public void BundleRoot_UsesTheManifestNameAsProject_AndAppliesFilesInNameOrder()
    {
        Write();
        File.WriteAllText(Path.Combine(_root, "compose", "docker-compose.zz-lock.linux.yml"), "services: {}");
        File.WriteAllText(Path.Combine(_root, "compose", "docker-compose.platform.linux.yml"), "services: {}");

        using var layout = Crosspose.Core.Orchestration.ComposeProjectLoader.Load(_root);

        Assert.Equal("demo-stack", layout.ProjectName);
        Assert.Equal(new[] { "docker-compose.platform.linux.yml", "docker-compose.zz-lock.linux.yml" }, layout.LinuxFiles.Select(f => Path.GetFileName(f.FullPath)));
    }
}
