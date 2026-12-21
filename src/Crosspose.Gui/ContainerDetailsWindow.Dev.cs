using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using Crosspose.Core.Deployment;
using Crosspose.Core.Dev;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Crosspose.Gui;

public sealed class DevFolderRow : INotifyPropertyChanged
{
    private string? _path;

    public required string Variable { get; init; }
    public required string Label { get; init; }
    public string? Hint { get; init; }
    public string HintText => string.IsNullOrWhiteSpace(Hint) ? "No hint in the dev profile" : $"Hint: {Hint}";

    public string? Path
    {
        get => _path;
        set { _path = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Path))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

// Dev tab: mount local folders over the service's dev mount points, watch them and reload.
public partial class ContainerDetailsWindow
{
    private readonly ObservableCollection<DevFolderRow> _devRows = new();
    private DevController? _devController;
    private DevServiceEntry? _devEntry;
    private bool _devLoaded;
    private bool _devBusy;

    [SupportedOSPlatform("windows")]
    private void LoadDevTab()
    {
        _devLoaded = true;
        DevFolderList.ItemsSource = _devRows;
        _devRows.Clear();
        _devEntry = null;
        DevActions.Visibility = Visibility.Collapsed;

        var root = DeploymentMetadataStore.FindDeploymentDirectory(_row.Project);
        if (root is null)
        {
            DevSummary.Text = "This container is not part of a crosspose deployment, so it has no dev profile.";
            return;
        }

        _devController = DevWatchHost.ControllerFor(root, _orchestrator, _logger, _row.Project);
        var manifest = _devController.LoadManifest();
        _devEntry = manifest.MatchContainer(_row.Id, _row.Project);
        if (_devEntry is null)
        {
            DevSummary.Text = manifest.Services.Count == 0
                ? "No dev profiles in this deployment. Add a dev: section for the service to the chart's dekompose config, then dekompose and deploy again."
                : $"No dev profile for this container. Services with one: {string.Join(", ", manifest.Services.Select(s => s.Service))}.";
            return;
        }

        foreach (var mount in _devEntry.Mounts)
        {
            _devRows.Add(new DevFolderRow
            {
                Variable = mount.Variable,
                Label = $"Mount over {mount.Target}{(mount.ReadOnly ? " (read-only)" : "")}",
                Hint = DevHints.Expand(mount.Hint),
                Path = _devController.SuggestedPath(_devEntry, mount.Variable)
            });
        }
        if (_devEntry.Build is not null)
        {
            _devRows.Add(new DevFolderRow
            {
                Variable = _devEntry.Build.Variable,
                Label = $"Build context ({_devEntry.Build.Dockerfile ?? "Dockerfile"})",
                Hint = DevHints.Expand(_devEntry.Build.Hint),
                Path = _devController.SuggestedPath(_devEntry, _devEntry.Build.Variable)
            });
        }

        DevActions.Visibility = Visibility.Visible;
        DevDebugToggle.Visibility = _devEntry.DebugOverride is null ? Visibility.Collapsed : Visibility.Visible;
        DevLog.Text = string.Join(Environment.NewLine, DevWatchHost.RecentFor(_devEntry.Service).Select(e => e.Message));
        DevWatchHost.Activity -= OnDevActivity;
        DevWatchHost.Activity += OnDevActivity;
        Unloaded += (_, _) => DevWatchHost.Activity -= OnDevActivity;
        RefreshDevState();
    }

    [SupportedOSPlatform("windows")]
    private void RefreshDevState()
    {
        if (_devController is null || _devEntry is null) return;
        var state = _devController.LoadState().Services.GetValueOrDefault(_devEntry.Service);
        var enabled = state?.Enabled == true;
        var watching = DevWatchHost.WatcherFor(_devController.Root).IsWatching(_devEntry.Service);
        DevSummary.Text = $"{_devEntry.Service} ({_devEntry.Os}): {(enabled ? "dev mode on" : "running the image")}. " +
                          $"On change: {string.Join(", ", _devEntry.Commands.Select(c => c.Name ?? c.Run).Append(_devEntry.EffectiveAction))}" +
                          $" (debounce {_devEntry.EffectiveDebounceMs} ms).";
        DevMountBtn.Content = enabled ? "Apply" : "Mount";
        DevUnmountBtn.IsEnabled = enabled && !_devBusy;
        DevReloadBtn.IsEnabled = enabled && !_devBusy;
        DevMountBtn.IsEnabled = !_devBusy;
        DevWatchToggle.IsEnabled = enabled;
        DevWatchToggle.IsChecked = watching;
        DevDebugToggle.IsEnabled = enabled && !_devBusy;
        DevDebugToggle.IsChecked = state?.Debug == true;
    }

    private void OnDevActivity(DevWatchEvent e)
    {
        if (_devEntry is null || !e.Service.Equals(_devEntry.Service, StringComparison.OrdinalIgnoreCase)) return;
        Dispatcher.InvokeAsync(() =>
        {
            DevLog.AppendText((DevLog.Text.Length > 0 ? Environment.NewLine : string.Empty) + e.Message);
            DevLog.ScrollToEnd();
        });
    }

    private void OnDevBrowse(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DevFolderRow row) return;
        var start = !string.IsNullOrWhiteSpace(row.Path) && Directory.Exists(row.Path) ? row.Path
                  : !string.IsNullOrWhiteSpace(row.Hint) && Directory.Exists(row.Hint) ? row.Hint
                  : null;
        var dialog = new OpenFolderDialog { Title = row.Label, InitialDirectory = start ?? string.Empty };
        if (dialog.ShowDialog(this) == true) row.Path = dialog.FolderName;
    }

    [SupportedOSPlatform("windows")]
    private async void OnDevMount(object sender, RoutedEventArgs e)
    {
        if (_devController is null || _devEntry is null) return;
        var paths = _devRows.Where(r => !string.IsNullOrWhiteSpace(r.Path)).ToDictionary(r => r.Variable, r => r.Path!.Trim());
        await RunDevActionAsync("mount", ct => _devController.MountAsync(_devEntry.Service, paths, ct));
    }

    [SupportedOSPlatform("windows")]
    private async void OnDevUnmount(object sender, RoutedEventArgs e)
    {
        if (_devController is null || _devEntry is null) return;
        DevWatchHost.WatcherFor(_devController.Root).Stop(_devEntry.Service);
        await RunDevActionAsync("unmount", ct => _devController.UnmountAsync(_devEntry.Service, ct));
    }

    [SupportedOSPlatform("windows")]
    private async void OnDevReload(object sender, RoutedEventArgs e)
    {
        if (_devController is null || _devEntry is null) return;
        await RunDevActionAsync("reload", ct => _devController.ReloadAsync(_devEntry.Service, ct));
    }

    [SupportedOSPlatform("windows")]
    private async void OnDevDebugToggle(object sender, RoutedEventArgs e)
    {
        if (_devController is null || _devEntry is null) return;
        var on = DevDebugToggle.IsChecked == true;
        await RunDevActionAsync(on ? "debug on" : "debug off", ct => _devController.SetDebugAsync(_devEntry.Service, on, ct));
    }

    [SupportedOSPlatform("windows")]
    private void OnDevWatchToggle(object sender, RoutedEventArgs e)
    {
        if (_devController is null || _devEntry is null) return;
        var watcher = DevWatchHost.WatcherFor(_devController.Root);
        if (DevWatchToggle.IsChecked == true) watcher.Start(_devEntry.Service);
        else watcher.Stop(_devEntry.Service);
        RefreshDevState();
    }

    [SupportedOSPlatform("windows")]
    private async Task RunDevActionAsync(string label, Func<CancellationToken, Task<DevActionResult>> action)
    {
        if (_devEntry is null) return;
        _devBusy = true;
        DevStatus.Text = $"{label}...";
        RefreshDevState();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var result = await action(cts.Token);
            DevStatus.Text = result.Success ? $"{label} done" : $"{label} failed";
            DevWatchHost.Record(new DevWatchEvent(_devEntry.Service, result.Message, !result.Success));
        }
        catch (Exception ex)
        {
            DevStatus.Text = $"{label} failed";
            _logger.LogError(ex, "event=dev.gui.failed service={Service} action={Action}", _devEntry.Service, label);
            DevWatchHost.Record(new DevWatchEvent(_devEntry.Service, $"{label} failed: {ex.Message}", true));
        }
        finally
        {
            _devBusy = false;
            RefreshDevState();
        }
    }
}
