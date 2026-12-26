using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Crosspose.Core.Kubernetes;
using Crosspose.Core.Orchestration;
using Microsoft.Extensions.Logging;

namespace Crosspose.Gui;

// Projects that dekompose --runtime kubernetes wrote: up/down through helm on minikube, live pods and their logs.
public partial class MainWindow
{
    private KubernetesOrchestrator? _kubernetes;
    private bool _refreshingPods;
    private string? _selectedPodName;

    public ObservableCollection<KubernetesPodStatus> KubernetesPods { get; } = new();

    private void InitializeKubernetes(Crosspose.Core.Diagnostics.ProcessRunner runner) =>
        _kubernetes = new KubernetesOrchestrator(runner, _loggerFactory.CreateLogger("crosspose.gui.kubernetes"));

    private static bool IsKubernetesProject(DeploymentRow? row) => row is not null && KubernetesBundle.IsBundle(row.FullPath);

    private async Task ExecuteKubernetesActionAsync(DeploymentRow row, ComposeAction action)
    {
        if (action is not (ComposeAction.Up or ComposeAction.Down or ComposeAction.Start or ComposeAction.Stop or ComposeAction.Restart))
        {
            MessageBox.Show(this, $"'{action.ToCommand()}' is not available for a Kubernetes project.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        row.PlatformStatus = action switch
        {
            ComposeAction.Up => "Installing...",
            ComposeAction.Down => "Uninstalling...",
            ComposeAction.Stop => "Stopping...",
            ComposeAction.Start => "Starting...",
            _ => "Restarting..."
        };
        _logStore.Write($"[kubernetes {action.ToCommand()}] {row.FullPath}");
        KubernetesStepResult result;
        try
        {
            result = action switch
            {
                ComposeAction.Up => await _kubernetes!.UpAsync(row.FullPath),
                ComposeAction.Down => await _kubernetes!.DownAsync(row.FullPath),
                ComposeAction.Stop => await _kubernetes!.StopAsync(row.FullPath),
                ComposeAction.Start => await _kubernetes!.StartAsync(row.FullPath),
                _ => await _kubernetes!.RestartAsync(row.FullPath)
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "event=gui.kubernetes.action_failed action={Action} path={Path}", action, row.FullPath);
            MessageBox.Show(this, $"Kubernetes {action.ToCommand()} failed.\n\n{ex.Message}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (!string.IsNullOrWhiteSpace(result.Output)) _logStore.Write(result.Output.TrimEnd());
        var label = $"{action.ToCommand()} @ {DateTime.Now:t}";
        row.LastAction = label;
        row.LastUpdated = DateTime.Now.ToString("g");
        Crosspose.Core.Deployment.DeploymentMetadataStore.Update(row.FullPath, metadata =>
        {
            metadata.LastAction = label;
            metadata.Project = row.Project;
            metadata.ChartVersion = row.Version;
        });
        if (!result.Succeeded)
        {
            _logger.LogWarning("event=gui.kubernetes.step_failed action={Action} path={Path}", action, row.FullPath);
            MessageBox.Show(this, $"Kubernetes {action.ToCommand()} stopped with an error. See Logs for the failing step.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        await RefreshKubernetesPodsAsync();
    }

    private async Task RefreshKubernetesPodsAsync()
    {
        var row = _selectedDeploymentRow;
        if (!IsKubernetesProject(row))
        {
            KubernetesPanel.Visibility = Visibility.Collapsed;
            return;
        }
        KubernetesPanel.Visibility = Visibility.Visible;
        KubernetesPanelTitle.Text = $"Kubernetes workloads: {row!.Project}";
        if (_refreshingPods || _kubernetes is null) return;
        _refreshingPods = true;
        try
        {
            var pods = await _kubernetes.PodsAsync(row.FullPath);
            KubernetesPods.Clear();
            foreach (var pod in pods) KubernetesPods.Add(pod);
            var running = pods.Where(p => !p.IsCompleted).ToList();
            row.PlatformStatus = pods.Count == 0 ? "Not installed" : $"{running.Count(p => p.IsReady)}/{running.Count} ready";
            if (_selectedPodName is not null)
                KubernetesPodsList.SelectedItem = KubernetesPods.FirstOrDefault(p => p.Name == _selectedPodName);
        }
        finally
        {
            _refreshingPods = false;
        }
    }

    private async void OnKubernetesPodSelected(object sender, SelectionChangedEventArgs e)
    {
        if (KubernetesPodsList.SelectedItem is not KubernetesPodStatus pod) return;
        if (pod.Name == _selectedPodName && KubernetesPodLog.Text.Length > 0) return;
        _selectedPodName = pod.Name;
        await LoadKubernetesPodLogAsync(pod.Name);
    }

    private async void OnKubernetesRefreshLogs(object sender, RoutedEventArgs e)
    {
        if (_selectedPodName is not null) await LoadKubernetesPodLogAsync(_selectedPodName);
    }

    private async Task LoadKubernetesPodLogAsync(string pod)
    {
        if (_kubernetes is null || _selectedDeploymentRow is null) return;
        KubernetesPodLogTitle.Text = $"Logs: {pod}";
        var text = await _kubernetes.LogsAsync(_selectedDeploymentRow.FullPath, pod);
        KubernetesPodLog.Text = text;
        KubernetesPodLog.ScrollToEnd();
    }
}
