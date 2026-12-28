using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Crosspose.Core.Bundles;

/// <summary>
/// crosspose-bundle.yml at the root of a ready-made bundle: rendered compose files plus what a machine needs to run them
/// (registries to sign in to, secrets to generate, steps to run after up). Carries no secret values.
/// </summary>
public sealed class BundleManifest
{
    public const string FileName = "crosspose-bundle.yml";

    public string Name { get; set; } = string.Empty;
    public string? Version { get; set; }
    /// <summary>Folder with the docker-compose.*.yml files, relative to the bundle root.</summary>
    public string Compose { get; set; } = "compose";
    public List<string> Registries { get; set; } = new();
    public List<BundleSecret> Secrets { get; set; } = new();
    public BundleHooks Hooks { get; set; } = new();
    /// <summary>Runs in place of crosspose's own compose up when set, from the bundle root with the bundle's environment.</summary>
    public BundleHook? Deploy { get; set; }

    /// <summary>The bundle root this manifest was read from.</summary>
    [YamlIgnore] public string Root { get; set; } = string.Empty;
    [YamlIgnore] public string ComposeDirectory => Path.GetFullPath(Path.Combine(Root, Compose));

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .IgnoreUnmatchedProperties()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();

    public static BundleManifest Parse(string yaml, string root)
    {
        var m = Deserializer.Deserialize<BundleManifest>(yaml) ?? new BundleManifest();
        m.Root = Path.GetFullPath(root);
        if (string.IsNullOrWhiteSpace(m.Name)) m.Name = new DirectoryInfo(m.Root).Name;
        return m;
    }

    public static BundleManifest? Load(string root)
    {
        var path = Path.Combine(root, FileName);
        return File.Exists(path) ? Parse(File.ReadAllText(path), root) : null;
    }

    /// <summary>The nearest bundle root at or above <paramref name="start"/>, at most <paramref name="levels"/> folders up.</summary>
    public static string? FindRoot(string start, int levels = 3)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(start));
        for (var i = 0; dir is not null && i <= levels; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, FileName))) return dir.FullName;
        }
        return null;
    }
}

public sealed class BundleSecret
{
    /// <summary>File to write, relative to the compose folder.</summary>
    public string? File { get; set; }
    /// <summary>Environment variable to set for compose and hooks.</summary>
    public string? Env { get; set; }
    /// <summary>password, text or self-signed-pfx.</summary>
    public string Generate { get; set; } = "password";
    /// <summary>Content for generate: text.</summary>
    public string? Value { get; set; }
    public int Length { get; set; } = 24;
    /// <summary>Certificate subject for generate: self-signed-pfx.</summary>
    public string Subject { get; set; } = "CN=localhost";
    /// <summary>Optional environment variable holding the pfx password; without it the pfx has none.</summary>
    public string? PasswordEnv { get; set; }
}

public sealed class BundleHooks
{
    public List<BundleHook> PostUp { get; set; } = new();
}

public sealed class BundleHook
{
    public string Name { get; set; } = string.Empty;
    /// <summary>Script path relative to the bundle root.</summary>
    public string Run { get; set; } = string.Empty;
    public List<string> Args { get; set; } = new();
    /// <summary>pwsh, powershell or sh (sh runs in the crosspose WSL distro).</summary>
    public string Shell { get; set; } = "pwsh";
    public int TimeoutMinutes { get; set; } = 30;
}
