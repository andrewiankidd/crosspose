using System.Text.Json;

namespace Crosspose.Core.Kubernetes;

/// <summary>One pod of a Kubernetes bundle, as <c>kubectl get pods</c> summarises it.</summary>
public sealed record KubernetesPodStatus(string Name, string Workload, string Phase, string Status, int ReadyContainers, int Containers, int Restarts, DateTimeOffset? Started)
{
    public string Ready => $"{ReadyContainers}/{Containers}";
    public bool IsReady => Containers > 0 && ReadyContainers == Containers;
    public bool IsCompleted => Phase == "Succeeded";

    /// <summary>True when <paramref name="workload"/> is empty, names this pod's workload, or prefixes the pod name.</summary>
    public bool MatchesWorkload(string? workload) =>
        string.IsNullOrWhiteSpace(workload)
        || Workload.Equals(workload, StringComparison.OrdinalIgnoreCase)
        || Name.StartsWith(workload, StringComparison.OrdinalIgnoreCase);

    /// <summary>A <c>kubectl get pods</c>-style table with the workload column crosspose groups by.</summary>
    public static string FormatTable(IEnumerable<KubernetesPodStatus> pods, DateTimeOffset now)
    {
        var rows = pods.Select(p => new[] { p.Workload, p.Name, p.Ready, p.Status, p.Restarts.ToString(System.Globalization.CultureInfo.InvariantCulture), Age(p.Started, now) }).ToList();
        rows.Insert(0, ["WORKLOAD", "POD", "READY", "STATUS", "RESTARTS", "AGE"]);
        var widths = Enumerable.Range(0, 6).Select(i => rows.Max(r => r[i].Length)).ToArray();
        return string.Join(Environment.NewLine, rows.Select(r => string.Join("   ", r.Select((c, i) => i == 5 ? c : c.PadRight(widths[i]))).TrimEnd()));
    }

    private static string Age(DateTimeOffset? started, DateTimeOffset now)
    {
        if (started is null) return "-";
        var age = now - started.Value;
        if (age.TotalDays >= 1) return $"{(int)age.TotalDays}d{age.Hours}h";
        if (age.TotalHours >= 1) return $"{(int)age.TotalHours}h{age.Minutes}m";
        return age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m" : $"{Math.Max(0, (int)age.TotalSeconds)}s";
    }

    /// <summary>Parses <c>kubectl get pods -o json</c>. Status follows kubectl: a waiting or terminated reason (CrashLoopBackOff, Completed) wins over the phase.</summary>
    public static IReadOnlyList<KubernetesPodStatus> Parse(string json) => Parse(json, null);

    /// <summary>As <see cref="Parse(string)"/>, keeping only pods whose labels match one of <paramref name="selectors"/> (null keeps all).</summary>
    public static IReadOnlyList<KubernetesPodStatus> Parse(string json, IReadOnlyList<IReadOnlyDictionary<string, string>>? selectors)
    {
        var result = new List<KubernetesPodStatus>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return result;
        foreach (var pod in items.EnumerateArray())
        {
            var metadata = pod.GetProperty("metadata");
            var name = metadata.GetProperty("name").GetString() ?? string.Empty;
            if (selectors is not null && !selectors.Any(s => Matches(metadata, s))) continue;
            var workload = Label(metadata, "app.kubernetes.io/name") ?? Label(metadata, "app") ?? Label(metadata, "job-name") ?? name;
            var status = pod.TryGetProperty("status", out var s) ? s : default;
            var phase = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("phase", out var p) ? p.GetString() ?? "Unknown" : "Unknown";
            var containers = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("containerStatuses", out var cs) ? cs.EnumerateArray().ToList() : [];
            var declared = pod.TryGetProperty("spec", out var spec) && spec.TryGetProperty("containers", out var sc) ? sc.GetArrayLength() : containers.Count;
            var reason = containers.Select(Reason).FirstOrDefault(r => r is not null);
            DateTimeOffset? started = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("startTime", out var st) && st.TryGetDateTimeOffset(out var t) ? t : null;
            if (metadata.TryGetProperty("deletionTimestamp", out _)) reason = "Terminating";
            result.Add(new KubernetesPodStatus(
                name, workload, phase, reason ?? phase,
                containers.Count(c => c.TryGetProperty("ready", out var r) && r.GetBoolean()),
                declared,
                containers.Sum(c => c.TryGetProperty("restartCount", out var rc) ? rc.GetInt32() : 0),
                started));
        }
        return result.OrderBy(r => r.Workload, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The <c>spec.selector.matchLabels</c> of each workload in <c>kubectl get -o json</c> output (a List or a single object).</summary>
    public static IReadOnlyList<IReadOnlyDictionary<string, string>> ParseSelectors(string json)
    {
        var result = new List<IReadOnlyDictionary<string, string>>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        using var doc = JsonDocument.Parse(json);
        var objects = doc.RootElement.TryGetProperty("items", out var items) ? items.EnumerateArray().ToList() : [doc.RootElement];
        foreach (var item in objects)
        {
            if (!item.TryGetProperty("spec", out var spec) || !spec.TryGetProperty("selector", out var selector) || selector.ValueKind != JsonValueKind.Object) continue;
            if (!selector.TryGetProperty("matchLabels", out var match) || match.ValueKind != JsonValueKind.Object) continue;
            var labels = match.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty, StringComparer.Ordinal);
            if (labels.Count > 0) result.Add(labels);
        }
        return result;
    }

    private static bool Matches(JsonElement metadata, IReadOnlyDictionary<string, string> selector) =>
        metadata.TryGetProperty("labels", out var labels)
        && selector.All(kv => labels.TryGetProperty(kv.Key, out var v) && v.GetString() == kv.Value);

    private static string? Reason(JsonElement container)
    {
        if (!container.TryGetProperty("state", out var state)) return null;
        foreach (var key in new[] { "waiting", "terminated" })
            if (state.TryGetProperty(key, out var detail) && detail.TryGetProperty("reason", out var reason))
                return reason.GetString();
        return null;
    }

    private static string? Label(JsonElement metadata, string key) =>
        metadata.TryGetProperty("labels", out var labels) && labels.TryGetProperty(key, out var value) ? value.GetString() : null;
}
