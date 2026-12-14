namespace Crosspose.Dekompose.Core.Services;

public sealed record ConversionSummary(IReadOnlyList<string> WindowsServices, IReadOnlyList<string> LinuxServices);
