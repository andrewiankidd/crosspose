using Crosspose.Core.Configuration;
using Crosspose.Core.Dev;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;

namespace Crosspose.Dekompose.Core.Services;

/// <summary>
/// Turns the <c>dev:</c> profiles of the matching rule sets into compose override files under <c>dev/</c> (one per service,
/// plus one for debugging) and the manifest crosspose reads to offer dev mode. Host folders stay compose variables, so the
/// files are the same on every machine.
/// </summary>
public static class DevOverlayBuilder
{
    private static readonly ISerializer Serializer = new SerializerBuilder()
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public sealed record ServiceLocation(string Service, string Workload, string Os);

    public static DevManifest Write(
        string outputDirectory,
        IEnumerable<ServiceLocation> services,
        IReadOnlyList<DekomposeRuleSet> ruleSets,
        ILogger logger)
    {
        var profiles = new Dictionary<string, DekomposeDevService>(StringComparer.OrdinalIgnoreCase);
        foreach (var rules in ruleSets)
        {
            foreach (var (name, profile) in rules.Dev) profiles[name] = profile;
        }

        var manifest = new DevManifest();
        if (profiles.Count == 0) return manifest;

        var devDir = Path.Combine(outputDirectory, DevManifest.DirectoryName);
        var located = services.ToList();
        foreach (var (name, devService) in profiles)
        {
            var location = located.FirstOrDefault(s => s.Service.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (location is null)
            {
                logger.LogWarning("event=dev.profile.unmatched service={Service} reason=no_such_service", name);
                continue;
            }

            var profile = devService.ForOs(location.Os);
            if (profile is null)
            {
                logger.LogInformation("Dev profile for {Service} has no {Os} section; skipped", name, location.Os);
                continue;
            }

            var entry = BuildEntry(location, profile);
            Directory.CreateDirectory(devDir);
            File.WriteAllText(Path.Combine(outputDirectory, entry.Override), BuildOverride(location, entry, profile));
            if (entry.DebugOverride is not null && profile.Debug is not null)
            {
                File.WriteAllText(Path.Combine(outputDirectory, entry.DebugOverride), BuildDebugOverride(location.Service, profile.Debug));
            }
            manifest.Services.Add(entry);
            logger.LogInformation("Wrote dev override for {Service} ({Os})", location.Service, location.Os);
        }

        if (manifest.Services.Count > 0) manifest.Save(outputDirectory);
        return manifest;
    }

    internal static DevServiceEntry BuildEntry(ServiceLocation location, DekomposeDevProfile profile)
    {
        var baseName = $"docker-compose.{location.Workload}.{location.Os}.{location.Service}";
        var entry = new DevServiceEntry
        {
            Service = location.Service,
            Workload = location.Workload,
            Os = location.Os,
            Override = $"{DevManifest.DirectoryName}/{baseName}.dev.yml",
            DebugOverride = profile.Debug is null ? null : $"{DevManifest.DirectoryName}/{baseName}.debug.yml",
            Watch = profile.Watch,
            Commands = profile.Commands
        };
        for (var i = 0; i < profile.Mounts.Count; i++)
        {
            var mount = profile.Mounts[i];
            entry.Mounts.Add(new DevMountEntry
            {
                Target = mount.Target,
                Hint = mount.Hint,
                ReadOnly = mount.ReadOnly,
                Variable = DevHints.Variable(location.Service, i.ToString(System.Globalization.CultureInfo.InvariantCulture))
            });
        }
        if (profile.Build is not null)
        {
            entry.Build = new DevBuildEntry
            {
                Hint = profile.Build.Hint,
                Dockerfile = profile.Build.Dockerfile,
                Variable = DevHints.Variable(location.Service, "BUILD")
            };
        }
        return entry;
    }

    internal static string BuildOverride(ServiceLocation location, DevServiceEntry entry, DekomposeDevProfile profile)
    {
        var service = new Dictionary<string, object?>();

        if (entry.Mounts.Count > 0)
        {
            service["volumes"] = entry.Mounts.Select(m =>
            {
                var volume = new Dictionary<string, object?>
                {
                    ["type"] = "bind",
                    ["source"] = Required(m.Variable, $"dev folder {m.Variable} for {location.Service}"),
                    ["target"] = m.Target
                };
                if (m.ReadOnly) volume["read_only"] = true;
                return volume;
            }).ToList();
        }

        if (entry.Build is not null && profile.Build is not null)
        {
            var build = new Dictionary<string, object?> { ["context"] = Required(entry.Build.Variable, $"dev build folder for {location.Service}") };
            if (!string.IsNullOrWhiteSpace(profile.Build.Dockerfile)) build["dockerfile"] = profile.Build.Dockerfile;
            if (!string.IsNullOrWhiteSpace(profile.Build.Target)) build["target"] = profile.Build.Target;
            if (profile.Build.Args.Count > 0) build["args"] = profile.Build.Args;
            service["build"] = build;
            // A local tag of its own, so leaving dev mode goes back to the registry image untouched.
            service["image"] = $"crosspose-dev/{location.Service}:local";
        }

        if (profile.Entrypoint.Count > 0) service["entrypoint"] = profile.Entrypoint;
        if (profile.Command.Count > 0) service["command"] = profile.Command;
        if (profile.Environment.Count > 0) service["environment"] = QuotedEnvironment.From(profile.Environment);
        if (!string.IsNullOrWhiteSpace(profile.User)) service["user"] = profile.User;

        var watchAction = ToComposeWatchAction(entry.EffectiveAction);
        if (watchAction is not null)
        {
            // A change in the build context always needs a rebuild; mounted folders take the profile's action.
            var watched = entry.Mounts.Select(m => (Variable: m.Variable, Action: watchAction))
                .Concat(entry.Build is null ? Enumerable.Empty<(string Variable, string Action)>() : new[] { (entry.Build.Variable, "rebuild") });
            service["develop"] = new Dictionary<string, object?>
            {
                ["watch"] = watched.Select(w =>
                {
                    var rule = new Dictionary<string, object?> { ["path"] = "${" + w.Variable + "}", ["action"] = w.Action };
                    if (profile.Watch?.Ignore.Count > 0) rule["ignore"] = profile.Watch.Ignore;
                    if (profile.Watch?.Include.Count > 0) rule["include"] = profile.Watch.Include;
                    return rule;
                }).ToList()
            };
        }

        return Header(location.Service) + Serializer.Serialize(new Dictionary<string, object?>
        {
            ["services"] = new Dictionary<string, object?> { [location.Service] = service }
        });
    }

    internal static string BuildDebugOverride(string serviceName, DekomposeDevDebug debug)
    {
        var service = new Dictionary<string, object?>();
        if (debug.Ports.Count > 0) service["ports"] = debug.Ports;
        if (debug.Entrypoint.Count > 0) service["entrypoint"] = debug.Entrypoint;
        if (debug.Command.Count > 0) service["command"] = debug.Command;
        if (debug.Environment.Count > 0) service["environment"] = QuotedEnvironment.From(debug.Environment);
        return Header(serviceName) + Serializer.Serialize(new Dictionary<string, object?>
        {
            ["services"] = new Dictionary<string, object?> { [serviceName] = service }
        });
    }

    // crosspose itself reloads on Podman; these let `docker compose watch` drive the same profile natively.
    private static string? ToComposeWatchAction(string action) => action switch
    {
        "rebuild" => "rebuild",
        "restart" or "recreate" => "restart",
        _ => null
    };

    private static string Required(string variable, string what) => "${" + variable + ":?" + what + " is not set}";

    private static string Header(string service) =>
        $"# Generated by dekompose from the chart's dev profile for {service}. crosspose adds it to the compose chain while dev mode is on.\n";
}
