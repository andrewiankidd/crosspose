using Crosspose.Core.Configuration;
using YamlDotNet.Serialization;

namespace Crosspose.Dekompose.Core.Services;

public sealed class TargetOsException(string message) : Exception(message);

/// <summary>Turns the target-os variants a chart's dekompose.yml offers into Helm values files for one targeted OS.</summary>
public static class TargetOsVariants
{
    public static readonly string[] SupportedOs = ["linux", "windows"];

    public static IReadOnlyList<string> WriteValuesFiles(IEnumerable<DekomposeRuleSet> ruleSets, string targetOs, string directory)
    {
        if (!SupportedOs.Contains(targetOs, StringComparer.OrdinalIgnoreCase))
            throw new TargetOsException($"--target-os must be one of: {string.Join(", ", SupportedOs)}.");

        var variants = ruleSets
            .Select(r => r.TargetOs.TryGetValue(targetOs, out var v) ? v : null)
            .Where(v => v is not null && v.Values.Count > 0)
            .ToList();

        if (variants.Count == 0)
            throw new TargetOsException($"The chart's dekompose.yml offers no {targetOs.ToLowerInvariant()} variant, so it cannot be targeted at {targetOs.ToLowerInvariant()} only.");

        Directory.CreateDirectory(directory);
        var serializer = new SerializerBuilder().WithQuotingNecessaryStrings(quoteYaml1_1Strings: true).Build();
        var files = new List<string>();
        for (var i = 0; i < variants.Count; i++)
        {
            var path = Path.Combine(directory, $"values-target-{targetOs.ToLowerInvariant()}-{i}.yaml");
            File.WriteAllText(path, serializer.Serialize(variants[i]!.Values));
            files.Add(path);
        }

        return files;
    }

    /// <summary>Merges each rule's target-os host-names for the targeted OS into the rule's own host-names.</summary>
    public static void ApplyHostNames(IEnumerable<DekomposeRuleSet> ruleSets, string targetOs)
    {
        foreach (var rule in ruleSets)
            if (rule.TargetOs.TryGetValue(targetOs, out var variant))
                foreach (var (service, hostName) in variant.HostNames)
                    rule.HostNames[service] = hostName;
    }
}
