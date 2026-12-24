using System.Text.Json;

namespace Crosspose.Core.Kubernetes;

/// <summary>One pod of a Kubernetes bundle, as <c>kubectl get pods</c> summarises it.</summary>
public sealed record KubernetesPodStatus(string Name, string Workload, string Phase, string Status, int ReadyContainers, int Containers, int Restarts, DateTimeOffset? Started)
{
    public string Ready => $"{ReadyContainers}/{Containers}";
    public bool IsReady => Containers > 0 && ReadyContainers == Containers;
    public bool IsCompleted => Phase == "Succeeded";

    /// <summary>Parses <c>kubectl get pods -o json</c>. Status follows kubectl: a waiting or terminated reason (CrashLoopBackOff, Completed) wins over the phase.</summary>
    public static IReadOnlyList<KubernetesPodStatus> Parse(string json)
    {
        var result = new List<KubernetesPodStatus>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return result;
        foreach (var pod in items.EnumerateArray())
        {
            var metadata = pod.GetProperty("metadata");
            var name = metadata.GetProperty("name").GetString() ?? string.Empty;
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
