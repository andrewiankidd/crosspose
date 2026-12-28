using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Crosspose.Core.Configuration;

namespace Crosspose.Gui;

public partial class App : Application
{
    public static bool IsDarkMode { get; private set; } = false;

    /// <summary>--view &lt;Charts|Compose Bundles|Projects|Containers|Images|Volumes&gt;: the view to open on.</summary>
    public static string? InitialView { get; private set; }

    /// <summary>--project &lt;name&gt;: the project to select in the Projects view.</summary>
    public static string? InitialProject { get; private set; }

    /// <summary>--container &lt;name&gt; [--tab &lt;header&gt;]: opens that container's details on the tab; with --screenshot, that window is captured.</summary>
    public static string? InitialContainer { get; private set; }

    public static string? InitialTab { get; private set; }

    /// <summary>--bundle &lt;dir&gt;, or the bundle the exe sits in (a folder above it with crosspose-bundle.yml): opened in Compose Bundles.</summary>
    public static string? InitialBundle { get; private set; }

    // Before anything reads AppDataLocator: a bundle keeps crosspose's data under its own .crosspose folder.
    private static void OpenBundleFromArgs(string[] args)
    {
        var i = Array.FindIndex(args, a => a.Equals("--bundle", StringComparison.OrdinalIgnoreCase));
        var root = i >= 0 && i < args.Length - 1 ? args[i + 1] : Crosspose.Core.Bundles.BundleManifest.FindRoot(AppContext.BaseDirectory);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        InitialBundle = Path.GetFullPath(root);
        if (!File.Exists(Path.Combine(InitialBundle, Crosspose.Core.Bundles.BundleManifest.FileName))) return;
        if (Environment.GetEnvironmentVariable("CROSSPOSE_PORTABLE_ROOT") is not null || File.Exists(Path.Combine(AppContext.BaseDirectory, ".portable"))) return;
        var data = Directory.CreateDirectory(Path.Combine(InitialBundle, ".crosspose")).FullName;
        Environment.SetEnvironmentVariable("CROSSPOSE_PORTABLE_ROOT", data, EnvironmentVariableTarget.Process);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        OpenBundleFromArgs(e.Args);
        base.OnStartup(e);

        // Linux stacks need no Administrator; only the Windows port proxy and firewall fixes do, and they elevate on their own.
        if (!AppDataLocator.IsRunningElevated)
            System.Diagnostics.Trace.TraceWarning("event=gui.not_elevated Port proxy and firewall fixes need Administrator; everything else runs as the user.");

        Crosspose.Ui.GuiSnapshot.Attach(this, e.Args);
        for (var i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i].Equals("--view", StringComparison.OrdinalIgnoreCase)) InitialView = e.Args[i + 1];
            if (e.Args[i].Equals("--project", StringComparison.OrdinalIgnoreCase)) InitialProject = e.Args[i + 1];
            if (e.Args[i].Equals("--container", StringComparison.OrdinalIgnoreCase)) InitialContainer = e.Args[i + 1];
            if (e.Args[i].Equals("--tab", StringComparison.OrdinalIgnoreCase)) InitialTab = e.Args[i + 1];
        }

        var cfg = CrossposeConfigurationStore.Load();
        if (cfg.Compose.Gui.DarkMode == true)
            ApplyTheme(dark: true);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (OperatingSystem.IsWindows()) DevWatchHost.StopAll();
        base.OnExit(e);
    }

    public static void ApplyTheme(bool dark)
    {
        IsDarkMode = dark;
        var dicts = Application.Current.Resources.MergedDictionaries;
        var darkDict = dicts.FirstOrDefault(d => d.Source?.OriginalString.Contains("Dark") == true);
        var lightDict = dicts.FirstOrDefault(d => d.Source?.OriginalString.Contains("Light") == true);
        if (darkDict is null || lightDict is null) return;

        dicts.Remove(darkDict);
        dicts.Remove(lightDict);
        if (dark)
        {
            dicts.Add(lightDict);
            dicts.Add(darkDict);
        }
        else
        {
            dicts.Add(darkDict);
            dicts.Add(lightDict);
        }
    }

    public static void ToggleTheme()
    {
        var dark = !IsDarkMode;
        ApplyTheme(dark);
        var cfg = CrossposeConfigurationStore.Load();
        cfg.Compose.Gui.DarkMode = dark ? true : null;
        CrossposeConfigurationStore.Save(cfg);
    }
}

public class StatusBrushConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        var state = value?.ToString()?.ToLowerInvariant() ?? string.Empty;
        return state switch
        {
            "running" => new SolidColorBrush(Color.FromRgb(34, 197, 94)),   // green
            "available" => new SolidColorBrush(Color.FromRgb(34, 197, 94)), // green for images/volumes
            "paused" => new SolidColorBrush(Color.FromRgb(234, 179, 8)),    // amber
            "unhealthy" => new SolidColorBrush(Color.FromRgb(234, 179, 8)), // amber — running but healthcheck failing
            "starting" => new SolidColorBrush(Color.FromRgb(234, 179, 8)),  // amber — healthcheck not yet passing
            _ => new SolidColorBrush(Color.FromRgb(239, 68, 68))            // red
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotImplementedException();
}

public class PlatformIconConverter : System.Windows.Data.IValueConverter
{
    private static readonly Uri WinIcon = new("pack://application:,,,/logo_win.ico", UriKind.Absolute);
    private static readonly Uri LinIcon = new("pack://application:,,,/logo_lin.ico", UriKind.Absolute);

    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        var host = value?.ToString()?.Trim().ToLowerInvariant();
        var uri = host is not null && host.StartsWith("win") ? WinIcon : LinIcon;
        try
        {
            return new BitmapImage(uri);
        }
        catch
        {
            return null!;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotImplementedException();
}
