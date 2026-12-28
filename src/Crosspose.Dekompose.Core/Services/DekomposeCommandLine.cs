namespace Crosspose.Dekompose.Core.Services;

/// <summary>What a front end (the Dekompose GUI) asks the Dekompose CLI to do.</summary>
public sealed record DekomposeCommandRequest(
    string Chart,
    IReadOnlyList<string> ValuesFiles,
    string OutputDirectory,
    string Runtime = DekomposeCommandLine.ComposeRuntime,
    string? ChartVersion = null,
    string? DekomposeConfig = null,
    string TargetOs = "mixed",
    string? Profiles = null,
    bool Compress = false,
    bool IncludeInfra = false,
    bool RemapPorts = false,
    bool EnableWindows = false,
    bool ResourceLimits = false);

public static class DekomposeCommandLine
{
    public const string ComposeRuntime = "compose";
    public const string KubernetesRuntime = "kubernetes";

    public static IReadOnlyList<string> Runtimes { get; } = [ComposeRuntime, KubernetesRuntime];

    /// <summary>The Kubernetes target runs Linux workloads only: a windows choice becomes linux; mixed renders the chart as is and the CLI refuses Windows workloads.</summary>
    public static string EffectiveTargetOs(string runtime, string targetOs) =>
        string.Equals(runtime, KubernetesRuntime, StringComparison.OrdinalIgnoreCase) && targetOs == "windows" ? "linux" : targetOs;

    public static string Build(DekomposeCommandRequest request)
    {
        var args = new List<string> { "--chart", Quote(request.Chart) };
        foreach (var values in request.ValuesFiles.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            args.Add("--values");
            args.Add(Quote(values));
        }
        args.Add("--output");
        args.Add(Quote(request.OutputDirectory));
        if (string.Equals(request.Runtime, KubernetesRuntime, StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--runtime");
            args.Add(KubernetesRuntime);
        }
        if (!string.IsNullOrWhiteSpace(request.ChartVersion))
        {
            args.Add("--chart-version");
            args.Add(Quote(request.ChartVersion));
        }
        if (!string.IsNullOrWhiteSpace(request.DekomposeConfig))
        {
            args.Add("--dekompose-config");
            args.Add(Quote(request.DekomposeConfig));
        }
        var targetOs = EffectiveTargetOs(request.Runtime, request.TargetOs);
        if (targetOs is "linux" or "windows")
        {
            args.Add("--target-os");
            args.Add(targetOs);
        }
        if (!string.IsNullOrWhiteSpace(request.Profiles))
        {
            args.Add("--profile");
            args.Add(Quote(request.Profiles.Trim()));
        }
        if (request.Compress) args.Add("--compress");
        if (request.IncludeInfra) args.Add("--infra");
        if (request.RemapPorts) args.Add("--remap-ports");
        if (request.EnableWindows) args.Add("--enable-windows");
        if (request.ResourceLimits) args.Add("--resource-limits");
        return string.Join(" ", args);
    }

    private static string Quote(string value) => $"\"{value}\"";
}
