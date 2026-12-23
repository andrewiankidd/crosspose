using System.Collections.Generic;
namespace Crosspose.Doctor.Core;

public sealed class DoctorSettings
{
    public List<string> AdditionalChecks { get; set; } = new();
    public bool OfflineMode { get; set; } = false;
    public Crosspose.Core.Configuration.ContainerPlatforms Platforms { get; set; } = Crosspose.Core.Configuration.ContainerPlatforms.Both;

    /// <summary>Where <see cref="Platforms"/> came from: "workloads" (deployed and newest dekompose compose files) or "config" (crosspose.yml platforms, used before anything is dekomposed).</summary>
    public string PlatformsSource { get; set; } = "config";

    public static DoctorSettings Load()
    {
        var config = Crosspose.Core.Configuration.CrossposeConfigurationStore.Load();
        // Checks follow the workloads: Windows checks only register when a deployed or about-to-deploy bundle has Windows compose files.
        var fromWorkloads = Crosspose.Core.Deployment.WorkloadPlatforms.Detect(
            Crosspose.Core.Configuration.CrossposeEnvironment.DeploymentDirectory,
            Crosspose.Core.Configuration.CrossposeEnvironment.OutputDirectory);
        var useWorkloads = fromWorkloads != Crosspose.Core.Configuration.ContainerPlatforms.None;
        return new DoctorSettings
        {
            AdditionalChecks = config.Doctor.AdditionalChecks ?? new List<string>(),
            OfflineMode = config.OfflineMode,
            Platforms = useWorkloads ? fromWorkloads : config.EffectivePlatforms,
            PlatformsSource = useWorkloads ? "workloads" : "config",
        };
    }

    public static void Save(DoctorSettings settings)
    {
        var config = Crosspose.Core.Configuration.CrossposeConfigurationStore.Load();
        config.Doctor.AdditionalChecks = settings.AdditionalChecks ?? new List<string>();
        config.OfflineMode = settings.OfflineMode;
        Crosspose.Core.Configuration.CrossposeConfigurationStore.Save(config);
    }

    public static bool IsOfflineMode =>
        Crosspose.Core.Configuration.CrossposeConfigurationStore.Load().OfflineMode;

    public static void SetOfflineMode(bool value)
    {
        var config = Crosspose.Core.Configuration.CrossposeConfigurationStore.Load();
        config.OfflineMode = value;
        Crosspose.Core.Configuration.CrossposeConfigurationStore.Save(config);
    }

    public static string GetSettingsPath() =>
        Crosspose.Core.Configuration.CrossposeConfigurationStore.ConfigPath;
}
