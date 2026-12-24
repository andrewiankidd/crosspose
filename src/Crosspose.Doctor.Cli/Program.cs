using System.Reflection;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Logging;
using Crosspose.Doctor.Core.Checks;
using Crosspose.Doctor.Core;
using Microsoft.Extensions.Logging;

if (LaunchedOutsideShell())
{
    Console.WriteLine("This is a command line tool.");
    Console.WriteLine("You need to open cmd.exe and run it from there, or use the GUI.");
    return 1;
}

var runFixes = args.Any(a => a is "-f" or "--fix");
var settings = DoctorSettings.Load();
var enabledAdditionals = new HashSet<string>(settings.AdditionalChecks ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
foreach (var key in ParseAdditionalArgs(args))
{
    enabledAdditionals.Add(key);
}
if (args.Any(a => a is "-h" or "--help" or "/?"))
{
    PrintUsage();
    return 0;
}
if (args.Any(a => a is "-v" or "--version"))
{
    PrintVersion();
    return 0;
}
var platformArg = ParseOptionValue(args, "--platform");
ContainerPlatforms? platformOverride = null;
if (platformArg.Present)
{
    platformOverride = ContainerPlatformSettings.ParseCliValue(platformArg.Value);
    if (platformOverride is null)
    {
        Console.Error.WriteLine($"event=doctor.cli.invalid_platform value={platformArg.Value ?? "(missing)"} Use --platform linux, windows, both or kubernetes.");
        return 2;
    }
}
var platforms = platformOverride ?? settings.Platforms;

using var loggerFactory = CrossposeLoggerFactory.Create(LogLevel.Information);
var logger = loggerFactory.CreateLogger("crosspose.doctor");
var runner = new ProcessRunner(loggerFactory.CreateLogger<ProcessRunner>());

if (settings.OfflineMode)
    logger.LogInformation("Offline mode active — connectivity checks (Azure CLI, ACR auth) suppressed.");
logger.LogInformation("Checking platforms {Platforms} (from {Source}).", platforms, platformOverride is null ? settings.PlatformsSource : "--platform");

// When --fix is passed, include AutoFix checks so autoheal runs in the script/CLI path too.
// Without --fix, AutoFix checks are excluded — they depend on persistent state (cooldown
// counters) that only accumulates correctly in the long-running GUI DoctorMonitor.
var CheckTimeout = TimeSpan.FromSeconds(90);
var checks = Crosspose.Doctor.Core.CheckCatalog.LoadAll(enabledAdditionals, offlineMode: settings.OfflineMode, platforms: platforms)
    .Where(c => runFixes || !c.AutoFix)
    .ToList();

const int MaxPasses = 3;
var failures = 0;
var rebootNeeded = false;
// Keep applying fixes while a restart is pending (one restart can cover several installs); stop at the first fix that fails then.
var rebootPending = false;
for (var pass = 1; pass <= MaxPasses; pass++)
{
    if (pass > 1) logger.LogInformation("Doctor pass {Pass}: re-checking after fixes.", pass);

    // Run all checks in parallel; collect results then print/fix in order.
    var checkTasks = checks.Select(async check =>
    {
        var checkLogger = loggerFactory.CreateLogger(check.Name);
        return (check, checkLogger, result: await RunCheckAsync(check, checkLogger));
    }).ToList();
    await Task.WhenAll(checkTasks);

    failures = 0;
    var fixedAny = false;
    foreach (var task in checkTasks)
    {
        var (check, checkLogger, result) = task.Result;

        // An earlier fix in this pass (e.g. importing the WSL distro) can change what this check sees.
        if (!result.IsSuccessful && fixedAny && !rebootPending) result = await RunCheckAsync(check, checkLogger);

        if (result.IsSuccessful)
        {
            if (pass == 1 || fixedAny) logger.LogInformation("✔ {Name}: {Message}", check.Name, result.Message);
            continue;
        }

        failures++;
        logger.LogWarning("✖ {Name}: {Message}", check.Name, result.Message);

        if (!runFixes || !check.CanFix || rebootNeeded) continue;

        logger.LogInformation("Attempting fix for {Name}...", check.Name);
        var fixResult = await check.FixAsync(runner, checkLogger, CancellationToken.None);
        var prefix = fixResult.Succeeded ? "✔" : "✖";
        logger.LogInformation("{Prefix} Fix result: {Message}", prefix, fixResult.Message);
        if (fixResult.Succeeded)
        {
            fixedAny = true;
            failures--;
        }

        rebootPending = rebootPending || RebootState.IsPending();
        if (rebootPending && !fixResult.Succeeded)
        {
            rebootNeeded = true;
            logger.LogWarning("event=doctor.reboot_required after={Name} Windows needs a restart before the remaining checks can pass.", check.Name);
        }
    }

    if (!runFixes || !fixedAny || rebootNeeded || rebootPending || failures == 0) break;
}

PersistAdditionalChanges(settings, enabledAdditionals, logger);

if (rebootNeeded || (failures > 0 && RebootState.IsPending()))
{
    logger.LogWarning("Restart Windows, then run Doctor with --fix again to finish setup.");
    return 3;
}

if (failures > 0)
{
    logger.LogWarning("Doctor completed with {Count} issue(s).", failures);
    logger.LogInformation(runFixes
        ? "Doctor could not fix the issues above; each message says what is still needed."
        : "Re-run with --fix to attempt automated remediation.");
    return 1;
}

logger.LogInformation("All checks passed.");
return 0;

async Task<CheckResult> RunCheckAsync(ICheckFix check, ILogger checkLogger)
{
    using var cts = new CancellationTokenSource(CheckTimeout);
    try
    {
        return await check.RunAsync(runner, checkLogger, cts.Token);
    }
    catch (OperationCanceledException)
    {
        return CheckResult.Failure($"Check timed out after {CheckTimeout.TotalSeconds:0}s.");
    }
}

static void PrintUsage()
{
    Console.WriteLine("crosspose doctor");
    Console.WriteLine($"  Version: {GetVersion()}");
    Console.WriteLine("  --fix, -f   Attempt to fix issues (best effort).");
    Console.WriteLine("  --enable-additional <key>   Enable additional checks (e.g., azure-cli).");
    Console.WriteLine("     (alias: --enable-optional)");
    Console.WriteLine("  --platform <linux|windows|both|kubernetes>   Check only these platforms for this run; kubernetes is experimental (overrides 'platforms' in crosspose.yml, not saved).");
    Console.WriteLine("  --help      Show this help text.");
    Console.WriteLine("  --version   Show version.");
}

static bool LaunchedOutsideShell() => !CrossposeEnvironment.IsShellAvailable;

static void PrintVersion() => Console.WriteLine(GetVersion());
static string GetVersion() => Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";

static (bool Present, string? Value) ParseOptionValue(string[] args, string name)
{
    for (int i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            return (true, i + 1 < args.Length ? args[i + 1] : null);
        if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            return (true, args[i][(name.Length + 1)..]);
    }
    return (false, null);
}

static IEnumerable<string> ParseAdditionalArgs(string[] args)
{
    var enabled = new List<string>();
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] is "--enable-additional" or "--enable-optional")
        {
            if (i + 1 >= args.Length) break;
            enabled.Add(args[i + 1]);
            i++;
        }
    }
    return enabled;
}

static void PersistAdditionalChanges(DoctorSettings settings, HashSet<string> enabledAdditionals, Microsoft.Extensions.Logging.ILogger logger)
{
    var current = new HashSet<string>(settings.AdditionalChecks ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
    if (current.SetEquals(enabledAdditionals)) return;

    settings.AdditionalChecks = enabledAdditionals.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    DoctorSettings.Save(settings);
    logger.LogInformation("Persisted additional checks to {Path}", DoctorSettings.GetSettingsPath());
}
