using System.Globalization;
using System.Text.RegularExpressions;

namespace Crosspose.Dekompose.Core.Services;

/// <summary>Translates a Kubernetes container's <c>resources</c> into compose service keys.</summary>
public static partial class ComposeResources
{
    /// <summary>
    /// <c>limits.memory</c> → <c>mem_limit</c>, <c>requests.memory</c> → <c>mem_reservation</c>, <c>limits.cpu</c> → <c>cpus</c>.
    /// Empty when the chart sets none; a value that is not a Kubernetes quantity is skipped and reported in <paramref name="skipped"/>.
    /// </summary>
    public static Dictionary<string, object?> From(object? resources, List<string>? skipped = null)
    {
        var result = new Dictionary<string, object?>();
        if (resources is not Dictionary<string, object?> map) return result;
        var limits = map.TryGetValue("limits", out var l) ? l as Dictionary<string, object?> : null;
        var requests = map.TryGetValue("requests", out var r) ? r as Dictionary<string, object?> : null;

        Add(result, "mem_limit", Value(limits, "memory"), Memory, "limits.memory", skipped);
        Add(result, "mem_reservation", Value(requests, "memory"), Memory, "requests.memory", skipped);
        Add(result, "cpus", Value(limits, "cpu"), Cpus, "limits.cpu", skipped);
        return result;
    }

    /// <summary>A Kubernetes memory quantity (<c>512Mi</c>, <c>1Gi</c>, <c>500M</c>, <c>1073741824</c>) as compose bytes with a unit (<c>512m</c>, <c>1g</c>), or null.</summary>
    public static string? Memory(string quantity)
    {
        var m = MemoryPattern().Match(quantity.Trim());
        if (!m.Success || !decimal.TryParse(m.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)) return null;
        var bytes = number * m.Groups[2].Value switch
        {
            "" => 1m,
            "Ki" => 1024m,
            "Mi" => 1024m * 1024,
            "Gi" => 1024m * 1024 * 1024,
            "Ti" => 1024m * 1024 * 1024 * 1024,
            "k" => 1000m,
            "M" => 1000m * 1000,
            "G" => 1000m * 1000 * 1000,
            "T" => 1000m * 1000 * 1000 * 1000,
            _ => 0m
        };
        if (bytes <= 0) return null;
        var whole = decimal.Ceiling(bytes);
        foreach (var (unit, size) in new[] { ("g", 1024m * 1024 * 1024), ("m", 1024m * 1024), ("k", 1024m) })
            if (whole % size == 0) return (whole / size).ToString(CultureInfo.InvariantCulture) + unit;
        return whole.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A Kubernetes CPU quantity (<c>500m</c>, <c>2</c>, <c>0.5</c>) as compose <c>cpus</c> (<c>0.5</c>, <c>2</c>), or null.</summary>
    public static string? Cpus(string quantity)
    {
        var q = quantity.Trim();
        var milli = q.EndsWith('m');
        if (!decimal.TryParse(milli ? q[..^1] : q, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) || value <= 0) return null;
        var cores = milli ? value / 1000m : value;
        return cores.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string? Value(Dictionary<string, object?>? map, string key) =>
        map is not null && map.TryGetValue(key, out var v) && v is not null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

    private static void Add(Dictionary<string, object?> result, string key, string? raw, Func<string, string?> convert, string source, List<string>? skipped)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var value = convert(raw);
        if (value is null) skipped?.Add($"{source}={raw}");
        else result[key] = value;
    }

    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)(Ki|Mi|Gi|Ti|k|M|G|T)?$")]
    private static partial Regex MemoryPattern();
}
