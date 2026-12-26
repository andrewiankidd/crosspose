using System.Text.Json.Nodes;

namespace Crosspose.Core.Kubernetes;

/// <summary>
/// Jobs of a release that failed because they ran before the workloads they call were ready. Argo CD orders them by
/// sync wave; helm starts everything at once, so <c>up</c> runs a failed Job again once the workloads are ready.
/// </summary>
public static class KubernetesJobs
{
    /// <summary>The release's Jobs (by helm's release annotation or the instance label) whose Failed condition is True.</summary>
    public static IReadOnlyList<JsonObject> FailedReleaseJobs(string jobsJson, string release)
    {
        var result = new List<JsonObject>();
        if (string.IsNullOrWhiteSpace(jobsJson) || JsonNode.Parse(jobsJson)?["items"] is not JsonArray items) return result;
        foreach (var job in items.OfType<JsonObject>())
        {
            var metadata = job["metadata"] as JsonObject;
            var owner = (string?)metadata?["annotations"]?["meta.helm.sh/release-name"] ?? (string?)metadata?["labels"]?["app.kubernetes.io/instance"];
            if (owner != release) continue;
            var failed = (job["status"]?["conditions"] as JsonArray)?.OfType<JsonObject>()
                .Any(c => (string?)c["type"] == "Failed" && (string?)c["status"] == "True") ?? false;
            if (failed) result.Add(job);
        }
        return result;
    }

    /// <summary>The Job as it can be created again: no status, server fields or the selector and labels the Job controller adds.</summary>
    public static JsonObject Rerunnable(JsonObject job)
    {
        var copy = (JsonObject)job.DeepClone();
        copy.Remove("status");
        if (copy["metadata"] is JsonObject metadata)
        {
            foreach (var key in new[] { "uid", "resourceVersion", "creationTimestamp", "managedFields", "generation", "selfLink" })
                metadata.Remove(key);
            RemoveControllerLabels(metadata["labels"] as JsonObject);
        }
        if (copy["spec"] is JsonObject spec)
        {
            spec.Remove("selector");
            spec.Remove("manualSelector");
            RemoveControllerLabels(spec["template"]?["metadata"]?["labels"] as JsonObject);
        }
        return copy;
    }

    private static void RemoveControllerLabels(JsonObject? labels)
    {
        if (labels is null) return;
        foreach (var key in labels.Select(kv => kv.Key).Where(k => k.EndsWith("controller-uid", StringComparison.Ordinal) || k.EndsWith("job-name", StringComparison.Ordinal)).ToList())
            labels.Remove(key);
    }
}
