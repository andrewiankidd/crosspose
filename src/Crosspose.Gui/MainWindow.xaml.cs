using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Threading;
using Crosspose.Core.Configuration;
using Crosspose.Core.Diagnostics;
using Crosspose.Core.Logging.Internal;
using Crosspose.Core.Orchestration;
using Crosspose.Core.Deployment;
using Crosspose.Doctor.Core;
using Crosspose.Doctor.Core.Checks;
using Crosspose.Ui;
using Microsoft.Extensions.Logging;

namespace Crosspose.Gui;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly DockerContainerRunner _dockerRunner;
    private readonly PodmanContainerRunner _podmanRunner;
    private readonly CombinedContainerPlatformRunner _combinedRunner;
    private readonly ComposeOrchestrator _composeOrchestrator;
    private readonly InMemoryLogStore _logStore;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly DefinitionDeploymentService _deploymentService;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ProcessRunner _doctorRunner;
    private DoctorMonitor? _doctorMonitor;
    private readonly ConcurrentDictionary<string, bool> _checkResults = new();
    private bool _isRefreshing;
    private bool _pendingRefresh;
    private Task _refreshTask = Task.CompletedTask;
    private ProjectEntry? _selectedProjectEntry;
    private DeploymentRow? _selectedDeploymentRow;

    // Pull progress tracking
    private readonly ConcurrentDictionary<string, (double Current, double Total)> _pullLayers = new();
    private ContainerRow? _pullPlaceholder;
    private string? _pullingProject;
    private static readonly Regex PullProgressRegex = new(
        @"([0-9a-f]{8,12})\s+\S+.*?([\d.]+)(KB|MB|GB|TB|B)\/([\d.]+)(KB|MB|GB|TB|B)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Doctor status indicator
    private enum DoctorPollState { Unknown, Checking, Ready, NeedsAttention }
    private DoctorPollState _doctorPollState = DoctorPollState.Unknown;
    private string _doctorStatusTooltip = "Click to open Crosspose Doctor";
    public string DoctorStatusLabel => _doctorPollState switch
    {
        DoctorPollState.Ready => "Ready",
        DoctorPollState.NeedsAttention => "Needs Attention",
        DoctorPollState.Checking => "Checking...",
        _ => "Unknown"
    };
    public bool DoctorIsReady => _doctorPollState == DoctorPollState.Ready;
    public bool DoctorIsNeedsAttention => _doctorPollState == DoctorPollState.NeedsAttention;
    public string DoctorStatusTooltip => _doctorStatusTooltip;

    public ObservableCollection<ProjectGroupRow> ContainerGroups { get; } = new();
    public ObservableCollection<ContainerRow> AllContainers { get; } = new();
    public ObservableCollection<ProjectEntry> Projects { get; } = new();
    public ObservableCollection<ImageRow> Images { get; } = new();
    public ObservableCollection<VolumeRow> Volumes { get; } = new();
    public ObservableCollection<DeploymentRow> Deployments { get; } = new();
    public ObservableCollection<ChartFileRow> Charts { get; } = new();
    public string LogOutput => _logStore.ReadAll();


    private string _infoText = string.Empty;
    public string InfoText
    {
        get => _infoText;
        set
        {
            if (_infoText != value)
            {
                _infoText = value;
                OnPropertyChanged(nameof(InfoText));
            }
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        if (Crosspose.Ui.GuiSnapshot.IsActive) Crosspose.Ui.GuiSnapshot.Hide(this);
        Title = AppDataLocator.WithPortableSuffix(Title);
        _logStore = new InMemoryLogStore();
        _logStore.OnWrite += _ => OnPropertyChanged(nameof(LogOutput));
        _logStore.OnWrite += OnPullLogWrite;
        _loggerFactory = Crosspose.Core.Logging.CrossposeLoggerFactory.Create(LogLevel.Information, _logStore);
        _logger = _loggerFactory.CreateLogger("crosspose.gui");

        var processRunner = new ProcessRunner(_loggerFactory.CreateLogger<ProcessRunner>())
        {
            OutputHandler = line => _logStore.Write(line)
        };
        _dockerRunner = new DockerContainerRunner(processRunner);
        _podmanRunner = new PodmanContainerRunner(processRunner, runInsideWsl: true, wslDistribution: CrossposeEnvironment.WslDistro);
        _combinedRunner = new CombinedContainerPlatformRunner(Crosspose.Core.Configuration.CrossposeConfigurationStore.Load().EffectivePlatforms.HasFlag(Crosspose.Core.Configuration.ContainerPlatforms.Windows) ? _dockerRunner : null, _podmanRunner);
        _composeOrchestrator = new ComposeOrchestrator(_dockerRunner, _podmanRunner, _loggerFactory);
        InitializeKubernetes(processRunner);
        _deploymentService = new DefinitionDeploymentService();

        // Separate silent runner for Doctor status checks — no output piped to the log store
        _doctorRunner = new ProcessRunner(_loggerFactory.CreateLogger<ProcessRunner>());

        var intervalSeconds = GetRefreshIntervalSeconds();
        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(intervalSeconds)
        };
        _refreshTimer.Tick += async (_, _) => await RefreshCurrentViewAsync();

    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Propagate portable mode to child processes (Doctor.Gui, Dekompose.Gui, CLI tools)
        AppDataLocator.PropagatePortableMode();

        if (App.InitialBundle is { } bundle) OpenBundle(bundle, select: false);
        await PreloadAllViewsAsync();
        if (_openedBundles.Count > 0) await ShowOpenedBundleAsync(_openedBundles[^1]);
        _refreshTimer.Start();
        OnPropertyChanged(nameof(LogOutput));
        InfoText = "View and manage cross-platform compose bundles that are ready for use.";
        StartDoctorMonitor();
    }

    /// <summary>
    /// Navigates to the deepest view for which the user has data.
    /// Called after Stage 1 of preloading, so collections are already populated.
    /// Order: Charts → Compose Bundles → Projects → Containers (default).
    /// </summary>
    private void NavigateToSmartStartFromData()
    {
        if (App.InitialView is { } view)
        {
            var item = SidebarSetup.Items.OfType<ListBoxItem>().Concat(SidebarRuntime.Items.OfType<ListBoxItem>())
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), view, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                item.IsSelected = true;
                return;
            }
            _logger.LogWarning("event=gui.view_unknown view={View}", view);
        }
        if (Charts.Count == 0)      { SidebarSetup.SelectedIndex = 0; return; } // Charts
        if (Projects.Count == 0)    { SidebarSetup.SelectedIndex = 1; return; } // Compose Bundles
        if (Deployments.Count == 0) { SidebarRuntime.SelectedIndex = 0; return; } // Projects
        SidebarRuntime.SelectedIndex = 1; // Containers
    }

    /// <summary>
    /// Eagerly loads data for all views in the background so sidebar counts are populated
    /// from startup without waiting for the user to click each view.
    /// Stage 1 (awaited): fast filesystem data — Charts, Bundles, Projects.
    /// Stage 2 (fire-and-forget): runtime data — Containers, Images, Volumes.
    /// </summary>
    private async Task PreloadAllViewsAsync()
    {
        var chartsTask = Task.Run(() =>
        {
            var dir = CrossposeEnvironment.HelmChartsDirectory;
            Directory.CreateDirectory(dir);
            return Directory.EnumerateFiles(dir, "*.tgz")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Select(f =>
                {
                    var info = new FileInfo(f);
                    return new ChartFileRow
                    {
                        FileName = info.Name,
                        ChartName = ParseChartName(info.Name),
                        FullPath = info.FullName,
                        Version = ParseChartVersion(info.Name),
                        SizeDisplay = FormatFileSize(info.Length),
                        Modified = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                        ValuesFilePath = FindChartSiblingFile(info.FullName, ".values"),
                        DekomposeConfigPath = FindChartSiblingFile(info.FullName, ".dekompose"),
                    };
                }).ToList();
        });

        var bundlesTask = Task.Run(() =>
        {
            var path = Path.GetFullPath(CrossposeEnvironment.OutputDirectory);
            if (!Directory.Exists(path)) return new List<ProjectEntry>();
            return Directory.GetFiles(path, "*.zip", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Select(zip =>
                {
                    var (_, metaVersion, metaCreated) = ReadChartYaml(zip);
                    return new ProjectEntry
                    {
                        Name = Path.GetFileNameWithoutExtension(zip),
                        Version = metaVersion ?? string.Empty,
                        Created = metaCreated ?? File.GetLastWriteTime(zip).ToString("g"),
                        FullPath = zip,
                        LastWriteTime = File.GetLastWriteTime(zip),
                        FileCount = 1
                    };
                }).ToList();
        });

        var deploymentsTask = Task.Run(() =>
            EnumerateDeploymentRows(CrossposeEnvironment.DeploymentDirectory));

        await Task.WhenAll(chartsTask, bundlesTask, deploymentsTask);

        await Dispatcher.InvokeAsync(() =>
        {
            Charts.Clear();
            foreach (var r in chartsTask.Result) Charts.Add(r);
            Projects.Clear();
            foreach (var r in bundlesTask.Result) Projects.Add(r);
            Deployments.Clear();
            foreach (var r in deploymentsTask.Result) Deployments.Add(r);
            UpdateSidebarCounts();
            NavigateToSmartStartFromData();
            _ = PreloadRuntimeDataAsync(GetCurrentView());
        });
    }

    private async Task PreloadRuntimeDataAsync(string smartStartView)
    {
        // Skip containers if normal navigation already triggered its load
        var tasks = new List<Task>();
        if (smartStartView != "Containers") tasks.Add(PreloadContainersAsync());
        tasks.Add(PreloadImagesAsync());
        tasks.Add(PreloadVolumesAsync());
        await Task.WhenAll(tasks);
    }

    private async Task PreloadContainersAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        try
        {
            await RefreshContainersInternal();
        }
        finally
        {
            _isRefreshing = false;
            if (_pendingRefresh)
            {
                _pendingRefresh = false;
                _ = ShowContainersAsync();
            }
        }
    }

    private async Task PreloadImagesAsync()
    {
        List<ImageRow> newImages;
        try
        {
            var detailTask = _combinedRunner.GetImagesDetailedAsync();
            var rawTask = _combinedRunner.GetImagesAsync();
            await Task.WhenAll(detailTask, rawTask);
            if (rawTask.Result.HasError)
                _logger.LogWarning("Image preload error: {Error}", rawTask.Result.Error);
            newImages = detailTask.Result.Select(img => new ImageRow
            {
                HostPlatform = NormalizePlatformIcon(img.HostPlatform, img.Platform),
                Platform = img.Platform,
                Name = img.Name,
                Tag = img.Tag,
                Id = img.Id,
                Size = img.Size,
                State = "available"
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Image preload failed.");
            return;
        }
        await Dispatcher.InvokeAsync(() =>
        {
            Images.Clear();
            foreach (var i in newImages) Images.Add(i);
            UpdateSidebarCounts();
        });
    }

    private async Task PreloadVolumesAsync()
    {
        List<VolumeRow> newVolumes;
        try
        {
            var detailTask = _combinedRunner.GetVolumesDetailedAsync();
            var rawTask = _combinedRunner.GetVolumesAsync();
            await Task.WhenAll(detailTask, rawTask);
            if (rawTask.Result.HasError)
                _logger.LogWarning("Volume preload error: {Error}", rawTask.Result.Error);
            newVolumes = detailTask.Result.Select(vol => new VolumeRow
            {
                HostPlatform = NormalizePlatformIcon(vol.HostPlatform, vol.Platform),
                Platform = vol.Platform,
                Name = vol.Name,
                Size = vol.Size,
                State = "available"
            }).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Volume preload failed.");
            return;
        }
        await Dispatcher.InvokeAsync(() =>
        {
            Volumes.Clear();
            foreach (var v in newVolumes) Volumes.Add(v);
            UpdateSidebarCounts();
        });
    }

    private void SetDoctorState(DoctorPollState state, string tooltip)
    {
        _doctorPollState = state;
        _doctorStatusTooltip = tooltip;
        OnPropertyChanged(nameof(DoctorStatusLabel));
        OnPropertyChanged(nameof(DoctorIsReady));
        OnPropertyChanged(nameof(DoctorIsNeedsAttention));
        OnPropertyChanged(nameof(DoctorStatusTooltip));
    }

    private void StartDoctorMonitor()
    {
        _doctorMonitor?.Dispose();
        _checkResults.Clear();
        var settings = DoctorSettings.Load();
        var checks = CheckCatalog.LoadAll(settings.AdditionalChecks, offlineMode: settings.OfflineMode, platforms: settings.Platforms);
        _doctorMonitor = new DoctorMonitor(checks, _doctorRunner, _loggerFactory);
        _doctorMonitor.CheckUpdated += OnDoctorCheckUpdated;
        _doctorMonitor.AutoFixApplied += OnDoctorAutoFixApplied;
        SetDoctorState(DoctorPollState.Checking, "Checking prerequisites...");
        _doctorMonitor.Start();
    }

    private void OnDoctorCheckUpdated(ICheckFix check, CheckResult result)
    {
        _checkResults[check.Name] = result.IsSuccessful;
        var failedNames = _checkResults.Where(kvp => !kvp.Value).Select(kvp => kvp.Key).ToList();
        Dispatcher.InvokeAsync(() =>
        {
            if (failedNames.Count == 0)
                SetDoctorState(DoctorPollState.Ready, "All prerequisites met. Click to open Doctor.");
            else
            {
                var summary = failedNames.Count == 1
                    ? failedNames[0]
                    : $"{failedNames[0]} (+{failedNames.Count - 1} more)";
                SetDoctorState(DoctorPollState.NeedsAttention, $"Needs attention: {summary}. Click to open Doctor.");
            }
        });
    }

    private void OnDoctorAutoFixApplied(ICheckFix check, FixResult fix)
    {
        if (fix.Succeeded)
            _logger.LogInformation("Doctor auto-fix succeeded for {Check}: {Message}", check.Name, fix.Message);
        else
            _logger.LogWarning("Doctor auto-fix failed for {Check}: {Message}", check.Name, fix.Message);
    }

    private void OnMainWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        _doctorMonitor?.Dispose();
    }

    private async Task ShowContainersAsync(bool force = false)
    {
        // ensure UI switches immediately even if a refresh is already running
        HideAllViews();
        ViewTitle.Text = "Containers";
        ContainersList.Visibility = Visibility.Visible;
        ContainersToolbar.Visibility = Visibility.Visible;

        if (_isRefreshing)
        {
            if (force)
            {
                _pendingRefresh = true;
            }
            return;
        }

        _isRefreshing = true;
        var firstLoad = AllContainers.Count == 0;
        if (firstLoad) ShowViewOverlay("Loading containers...");
        _refreshTask = RefreshContainersInternal();
        try
        {
            await _refreshTask.ConfigureAwait(false);
        }
        finally
        {
            await Dispatcher.InvokeAsync(() => { if (firstLoad) HideViewOverlay(); });
            _isRefreshing = false;
            if (_pendingRefresh)
            {
                _pendingRefresh = false;
                _ = ShowContainersAsync(); // fire and forget; no await to avoid recursion deadlock
            }
        }
    }

    private async Task RefreshContainersInternal()
    {
        var sw = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _logger.LogInformation("Refreshing containers view...");
        InfoText = "View and manage combined containers from Docker and Podman.";
        var previouslySelectedContainers = GetSelectedContainerIds();

        var detailTask = _combinedRunner.GetContainersGroupedByProjectAsync(includeAll: true, cancellationToken: cts.Token);
        var rawTask = _combinedRunner.GetContainersAsync(includeAll: true, cancellationToken: cts.Token);

        try
        {
            await Task.WhenAll(detailTask, rawTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Container refresh timed out after 15s.");
            return;
        }

        var rawContainers = rawTask.Result;
        if (rawContainers.HasError)
        {
            _logger.LogWarning("Container enumeration error: {Error}", rawContainers.Error);
        }

        var groups = detailTask.Result;
        _logger.LogInformation("Loaded {Count} containers in {Elapsed}ms", groups.Sum(g => g.Containers.Count), sw.ElapsedMilliseconds);

        var groupedRows = new Dictionary<string, List<ContainerRow>>(StringComparer.OrdinalIgnoreCase);
        var newContainers = new List<ContainerRow>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ContainerRow BuildRow(ContainerProcessInfo container, string projectKey)
        {
            var hostPlatform = string.IsNullOrWhiteSpace(container.HostPlatform)
                ? (container.Platform.Contains("podman", StringComparison.OrdinalIgnoreCase) ? "lin" : "win")
                : container.HostPlatform;
            hostPlatform = hostPlatform.Trim().ToLowerInvariant();

            return new ContainerRow
            {
                UniqueId = $"{container.Platform}:{container.Id}",
                Platform = container.Platform,
                HostPlatform = hostPlatform,
                Id = container.Name,
                Image = container.Image,
                Ports = container.Ports,
                State = container.State,
                Status = container.Status,
                Health = container.Health,
                Project = projectKey,
                IsRunning = container.IsRunning,
                ExitState = DetermineExitState(container),
                IsSelected = previouslySelectedContainers.Contains($"{container.Platform}:{container.Id}")
            };
        }

        void AddRow(ContainerRow row)
        {
            newContainers.Add(row);
            if (!groupedRows.TryGetValue(row.Project, out var list))
            {
                list = new List<ContainerRow>();
                groupedRows[row.Project] = list;
            }
            list.Add(row);
            seenIds.Add(row.UniqueId);
            seenNames.Add(row.Id);
        }

        foreach (var group in groups)
        {
            var projectKey = string.IsNullOrWhiteSpace(group.Project) ? string.Empty : group.Project;
            foreach (var container in group.Containers)
            {
                var row = BuildRow(container, projectKey);
                AddRow(row);
            }
        }

        foreach (var extra in ParseDockerTable(rawContainers.Result.StandardOutput))
        {
            var uid = $"docker:{extra.Id}";
            if (seenIds.Contains(uid) || seenNames.Contains(extra.Name))
            {
                continue;
            }

            var projKey = extra.Project ?? string.Empty;
            var row = new ContainerRow
            {
                UniqueId = uid,
                Platform = "docker",
                HostPlatform = "win",
                Id = extra.Name,
                Image = extra.Image,
                Ports = extra.Ports,
                State = extra.State,
                Status = extra.Status,
                Project = projKey,
                IsRunning = extra.IsRunning,
                ExitState = DetermineExitState(extra),
                IsSelected = previouslySelectedContainers.Contains(uid)
            };

            AddRow(row);
        }

        var grouped = groupedRows
            .OrderBy(kvp => string.IsNullOrWhiteSpace(kvp.Key) ? 1 : 0)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new GroupedEntries(kvp.Key, kvp.Value))
            .ToList();
        await Dispatcher.InvokeAsync(() =>
        {
            var expansion = ContainerGroups.ToDictionary(p => p.Name, p => p.IsExpanded, StringComparer.OrdinalIgnoreCase);
            ContainerGroups.Clear();
            AllContainers.Clear();
            _pullPlaceholder = null;
            // Once real containers appear for the pulling project, the pull is done
            if (_pullingProject is not null && grouped.Any(g => g.Key.Equals(_pullingProject, StringComparison.OrdinalIgnoreCase)))
            {
                _pullingProject = null;
                _pullLayers.Clear();
            }
            foreach (var group in grouped)
            {
                var displayName = string.IsNullOrWhiteSpace(group.Key) ? "(unassigned)" : group.Key;
                var pg = new ProjectGroupRow
                {
                    Name = displayName,
                    IsExpanded = expansion.TryGetValue(displayName, out var ex) ? ex : true
                };
                foreach (var row in group.Rows)
                {
                    pg.Containers.Add(row);
                    AllContainers.Add(row);
                }
                ContainerGroups.Add(pg);
            }

            // If still waiting for images to pull, re-insert the placeholder so it stays
            // visible across container-list refreshes (podman ps won't show pulling containers).
            if (_pullingProject is not null)
            {
                _pullPlaceholder = CreatePullPlaceholder(_pullingProject);
                AllContainers.Add(_pullPlaceholder);
            }

            OnPropertyChanged(nameof(LogOutput));
            UpdateContainerButtons();
            OpenInitialContainer();
            UpdateSidebarCounts();
        });

        _isRefreshing = false;
    }

    private async Task RefreshCurrentViewAsync(bool force = false)
    {
        try
        {
            var selection = GetCurrentView();
            switch (selection)
            {
                case "Charts":
                    await ShowChartsAsync();
                    break;
                case "Compose Bundles":
                    await ShowProjectsAsync();
                    break;
                case "Projects":
                    await ShowDeploymentsAsync();
                    await RefreshKubernetesPodsAsync();
                    break;
                case "Containers":
                    await ShowContainersAsync(force);
                    break;
                case "Images":
                    await ShowImagesAsync(force);
                    break;
                case "Volumes":
                    await ShowVolumesAsync(force);
                    break;
                default:
                    await ShowContainersAsync(force);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh view {View}", GetCurrentView());
        }
    }

    private async Task ShowImagesAsync(bool force = false)
    {
        if (_isRefreshing && !force) return;
        _isRefreshing = true;
        HideAllViews();
        ViewTitle.Text = "Images";
        InfoText = "View and manage combined container images from Docker and Podman.";
        ImagesList.Visibility = Visibility.Visible;
        ImagesToolbar.Visibility = Visibility.Visible;

        _logger.LogInformation("Refreshing images view...");
        var newImages = new List<ImageRow>();
        var previouslySelectedImages = GetSelectedImageKeys();
        var firstLoad = Images.Count == 0;
        if (firstLoad) ShowViewOverlay("Loading images...");

        var detailTask = _combinedRunner.GetImagesDetailedAsync();
        var rawTask = _combinedRunner.GetImagesAsync();
        await Task.WhenAll(detailTask, rawTask);

        if (rawTask.Result.HasError)
        {
            _logger.LogWarning("Image enumeration error: {Error}", rawTask.Result.Error);
        }

        foreach (var img in detailTask.Result)
        {
            var host = NormalizePlatformIcon(img.HostPlatform, img.Platform);
            var row = new ImageRow
            {
                HostPlatform = host,
                Platform = img.Platform,
                Name = img.Name,
                Tag = img.Tag,
                Id = img.Id,
                Size = img.Size,
                State = "available"
            };
            row.IsSelected = previouslySelectedImages.Contains(BuildImageKey(row));
            newImages.Add(row);
        }

        await Dispatcher.InvokeAsync(() =>
        {
            Images.Clear();
            foreach (var i in newImages) Images.Add(i);
            UpdateImageButtons();
            UpdateSidebarCounts();
            if (firstLoad) HideViewOverlay();
        });

        _isRefreshing = false;
    }

    private async Task ShowVolumesAsync(bool force = false)
    {
        if (_isRefreshing && !force) return;
        _isRefreshing = true;
        HideAllViews();
        ViewTitle.Text = "Volumes";
        InfoText = "View and manage combined container volumes from Docker and Podman..";
        VolumesList.Visibility = Visibility.Visible;
        VolumesToolbar.Visibility = Visibility.Visible;

        _logger.LogInformation("Refreshing volumes view...");
        var newVolumes = new List<VolumeRow>();
        var previouslySelectedVolumes = GetSelectedVolumeKeys();
        var firstLoad = Volumes.Count == 0;
        if (firstLoad) ShowViewOverlay("Loading volumes...");

        var detailTask = _combinedRunner.GetVolumesDetailedAsync();
        var rawTask = _combinedRunner.GetVolumesAsync();
        await Task.WhenAll(detailTask, rawTask);

        if (rawTask.Result.HasError)
        {
            _logger.LogWarning("Volume enumeration error: {Error}", rawTask.Result.Error);
        }

        foreach (var vol in detailTask.Result)
        {
            var host = NormalizePlatformIcon(vol.HostPlatform, vol.Platform);
            var row = new VolumeRow
            {
                HostPlatform = host,
                Platform = vol.Platform,
                Name = vol.Name,
                Size = vol.Size,
                State = "available"
            };
            row.IsSelected = previouslySelectedVolumes.Contains(BuildVolumeKey(row));
            newVolumes.Add(row);
        }

        await Dispatcher.InvokeAsync(() =>
        {
            Volumes.Clear();
            foreach (var v in newVolumes) Volumes.Add(v);
            UpdateVolumeButtons();
            UpdateSidebarCounts();
            if (firstLoad) HideViewOverlay();
        });

        _isRefreshing = false;
    }

    private async Task ShowDeploymentsAsync()
    {
        HideAllViews();
        ViewTitle.Text = "Projects";
        InfoText = "View and manage cross-platform compose bundles that are ready for use.";
        DeploymentsList.Visibility = Visibility.Visible;
        DeploymentsToolbar.Visibility = Visibility.Visible;

        var deploymentRoot = CrossposeEnvironment.DeploymentDirectory;
        Directory.CreateDirectory(deploymentRoot);
        var previouslySelectedPath = _selectedDeploymentRow?.FullPath;
        if (Deployments.Count == 0) ShowViewOverlay("Loading projects...");

        try
        {
            var rows = await Task.Run(() => EnumerateDeploymentRows(deploymentRoot)).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                Deployments.Clear();
                DeploymentRow? match = null;
                foreach (var row in rows)
                {
                    Deployments.Add(row);
                    if (match is null &&
                        previouslySelectedPath is not null &&
                        previouslySelectedPath.Equals(row.FullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        match = row;
                    }
                    if (match is null && previouslySelectedPath is null && App.InitialProject is { } project &&
                        string.Equals(row.Project, project, StringComparison.OrdinalIgnoreCase))
                    {
                        match = row;
                    }
                }

                if (match is not null)
                {
                    _selectedDeploymentRow = match;
                    DeploymentsList.SelectedItem = match;
                    DeploymentsList.UpdateLayout();
                    DeploymentsList.ScrollIntoView(match);
                }
                else
                {
                    _selectedDeploymentRow = null;
                    DeploymentsList.SelectedItem = null;
                }
                UpdateDeploymentButtons();
                UpdateSidebarCounts();
            });

            // Populate container status in the background without blocking the view
            _ = Task.Run(async () =>
            {
                foreach (var row in rows)
                {
                    // A Kubernetes bundle's status comes from its pods (RefreshKubernetesPodsAsync), not from compose containers.
                    if (row.Runtime == "kubernetes") continue;
                    // Use the directory name as the project name — this matches how
                    // ComposeProjectLoader derives it, ensuring consistency with compose up.
                    var dirProjectName = Path.GetFileName(row.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var status = await GetDeploymentStatusAsync(row.FullPath, dirProjectName);
                    if (!string.IsNullOrWhiteSpace(status))
                        await Dispatcher.InvokeAsync(() => row.PlatformStatus = status);
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate deployments in {Directory}", deploymentRoot);
        }
        finally
        {
            await Dispatcher.InvokeAsync(HideViewOverlay);
        }
    }

    private async Task<string> GetDeploymentStatusAsync(string deploymentPath, string projectName)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var runner = new ProcessRunner(_loggerFactory.CreateLogger<ProcessRunner>());
            var states = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var total = 0;

            using var layout = ComposeProjectLoader.Load(deploymentPath);

            async Task QueryAsync(string tool, IReadOnlyList<ComposeFileEntry> files)
            {
                if (files.Count == 0) return;
                var fileArgs = string.Join(" ", files.Select(f => $"-f \"{f.FullPath}\""));
                var cmd = tool == "docker" ? "docker" : "wsl";
                var prefix = tool == "docker" ? "compose" : "-- podman compose";
                var args = $"{prefix} {fileArgs} -p {projectName} ps -a --format \"{{{{.State}}}}\"";
                var result = await runner.RunAsync(cmd, args, cancellationToken: cts.Token);
                if (!result.IsSuccess) return;
                foreach (var line in result.StandardOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var state = line.Trim().ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(state)) continue;
                    states[state] = states.GetValueOrDefault(state) + 1;
                    total++;
                }
            }

            await QueryAsync("docker", layout.WindowsFiles);
            if (layout.LinuxFiles.Count > 0)
            {
                // Label filter in the crosspose distro: podman-compose ps over many files outlives the timeout and the default distro has no project.
                var ps = await runner.RunAsync("wsl", $"-d {CrossposeEnvironment.WslDistro} -- podman ps -a --filter label=com.docker.compose.project={projectName} --format \"{{{{.State}}}} {{{{.ExitCode}}}}\"", cancellationToken: cts.Token);
                if (!ps.IsSuccess)
                    _logger.LogWarning("event=gui.project_status.podman_ps_failed project={Project} error={Error}", projectName, ps.StandardError.Trim());
                foreach (var line in ps.StandardOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Trim().ToLowerInvariant().Split(' ', 2);
                    var state = parts[0];
                    if (string.IsNullOrWhiteSpace(state)) continue;
                    // A one-shot job that exited 0 has done its work.
                    if (state is "exited" or "stopped" && parts.Length == 2 && parts[1].Trim() == "0") state = "completed";
                    states[state] = states.GetValueOrDefault(state) + 1;
                    total++;
                }
            }

            if (total == 0) return "Not running";

            var running = states.GetValueOrDefault("running");
            var completed = states.GetValueOrDefault("completed");
            if (completed > 0 && running + completed == total) return $"{running} running, {completed} completed";
            if (running == total) return $"{running}/{total} running";
            if (running > 0) return $"{running}/{total} running";

            // Show the dominant non-running state
            var dominant = states.OrderByDescending(kvp => kvp.Value).First();
            return $"{dominant.Value}/{total} {dominant.Key}";
        }
        catch
        {
            return string.Empty;
        }
    }

    private static List<DeploymentRow> EnumerateDeploymentRows(string deploymentRoot)
    {
        var rows = new List<DeploymentRow>();
        if (!Directory.Exists(deploymentRoot)) return rows;

        // Flat layout: each direct subdirectory IS a deployment (<project>[-suffix]/).
        foreach (var deployDir in Directory.GetDirectories(deploymentRoot))
        {
            var row = CreateDeploymentRow(deployDir);
            if (row is not null) rows.Add(row);
        }

        return rows
            .OrderByDescending(r => DateTime.TryParse(r.LastUpdated, out var parsed) ? parsed : DateTime.MinValue)
            .ToList();
    }

    private static DeploymentRow? CreateDeploymentRow(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var metadata = DeploymentMetadataStore.Read(directory);
        var kubernetes = Crosspose.Core.Kubernetes.KubernetesBundle.IsBundle(directory);
        if (metadata is null && !HasComposeFiles(directory) && !kubernetes)
        {
            return null;
        }

        var dirName = Path.GetFileName(directory);
        var info = new DirectoryInfo(directory);
        var lastAction = metadata?.LastAction;
        if (string.IsNullOrWhiteSpace(lastAction))
        {
            lastAction = "None";
        }

        return new DeploymentRow
        {
            Project = metadata?.Project ?? DeploymentMetadataStore.ExtractProjectFromDirName(dirName),
            Version = metadata?.ChartVersion ?? DefinitionDeploymentService.ChartVersionIn(directory) ?? string.Empty,
            FullPath = directory,
            Runtime = kubernetes ? "kubernetes" : "compose",
            LastAction = lastAction,
            LastUpdated = info.LastWriteTime.ToString("g")
        };
    }

    private static bool HasComposeFiles(string directory)
    {
        try
        {
            return Directory.GetFiles(directory, "docker-compose.*.yml", SearchOption.TopDirectoryOnly).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task ShowProjectsAsync()
    {
        HideAllViews();
        ViewTitle.Text = "Compose Bundles";
        InfoText = "View and manage your saved compose bundles. Deploy a bundle to bring it up as a stack.";
        ProjectsPanel.Visibility = Visibility.Visible;
        DefinitionsToolbar.Visibility = Visibility.Visible;
        _logger.LogInformation("Refreshing projects view...");

        // Preserve selection across refreshes.
        var selectedPath = _selectedProjectEntry?.FullPath;
        if (Projects.Count == 0) ShowViewOverlay("Loading compose bundles...");

        try
        {
            var basePath = CrossposeEnvironment.OutputDirectory;
            var path = Path.GetFullPath(basePath);
            var zips = await Task.Run(() =>
                Directory.Exists(path)
                    ? Directory.GetFiles(path, "*.zip", SearchOption.TopDirectoryOnly)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : Array.Empty<string>());

            Projects.Clear();

            foreach (var zip in zips)
            {
                var (_, metaVersion, metaCreated) = ReadChartYaml(zip);
                var entry = new ProjectEntry
                {
                    Name = Path.GetFileNameWithoutExtension(zip),
                    Version = metaVersion ?? string.Empty,
                    Created = metaCreated ?? File.GetLastWriteTime(zip).ToString("g"),
                    FullPath = zip,
                    LastWriteTime = File.GetLastWriteTime(zip),
                    FileCount = 1
                };
                Projects.Add(entry);
            }
            foreach (var opened in _openedBundles) Projects.Add(opened);

            if (!string.IsNullOrWhiteSpace(selectedPath))
            {
                var match = Projects.FirstOrDefault(p =>
                    p.FullPath.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    _selectedProjectEntry = match;
                    ProjectsListView.SelectedItem = match;
                    ProjectsListView.UpdateLayout();
                    ProjectsListView.ScrollIntoView(match);
                }
                else
                {
                    _selectedProjectEntry = null;
                }
            }
            else
            {
                _selectedProjectEntry = null;
            }
            UpdateProjectButtons();
            UpdateSidebarCounts();
            _logger.LogInformation("Found {Count} compose bundles under {Path}", Projects.Count, path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to enumerate compose project zip files.");
            _logStore.Write($"Compose bundles error: {ex.Message}");
            OnPropertyChanged(nameof(LogOutput));
        }
        finally
        {
            HideViewOverlay();
        }
    }

    private static string NormalizePlatformIcon(string hostPlatform, string platform)
    {
        var source = !string.IsNullOrWhiteSpace(hostPlatform) ? hostPlatform : platform;
        if (string.IsNullOrWhiteSpace(source)) return "lin";
        return source.IndexOf("win", StringComparison.OrdinalIgnoreCase) >= 0 ? "win" : "lin";
    }

    private static List<string> CollectComposeFailures(ComposeExecutionResult result)
    {
        var failures = new List<string>();
        if (result.DockerResult?.HasError == true)
        {
            failures.Add(FormatComposeFailure(result.DockerResult));
        }
        if (result.PodmanResult?.HasError == true)
        {
            failures.Add(FormatComposeFailure(result.PodmanResult));
        }
        if (failures.Count > 0) failures.AddRange(result.PortsInUse.Select(h => h.ToString()));
        return failures;
    }

    private static string FormatComposeFailure(PlatformCommandResult commandResult)
    {
        var error = commandResult.Error;
        if (string.IsNullOrWhiteSpace(error))
        {
            error = commandResult.Result.StandardOutput;
        }
        if (string.IsNullOrWhiteSpace(error))
        {
            error = $"Exit code {commandResult.Result.ExitCode}.";
        }
        return $"{commandResult.Platform}: {error.Trim()}";
    }

    private Task ShowChartsAsync()
    {
        HideAllViews();
        ViewTitle.Text = "Helm Charts";
        InfoText = "Manage downloaded Helm chart packages. Use 'New' to pull from a configured source, then 'Dekompose' to convert.";
        ChartsList.Visibility = Visibility.Visible;
        ChartsToolbar.Visibility = Visibility.Visible;

        // Preserve selection across refreshes.
        var selectedFile = (ChartsList.SelectedItem as ChartFileRow)?.FullPath;

        var dir = CrossposeEnvironment.HelmChartsDirectory;
        Directory.CreateDirectory(dir);
        Charts.Clear();
        foreach (var file in Directory.EnumerateFiles(dir, "*.tgz").OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var info = new FileInfo(file);
            Charts.Add(new ChartFileRow
            {
                FileName = info.Name,
                ChartName = ParseChartName(info.Name),
                FullPath = info.FullName,
                Version = ParseChartVersion(info.Name),
                SizeDisplay = FormatFileSize(info.Length),
                Modified = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                ValuesFilePath = FindChartSiblingFile(info.FullName, ".values"),
                DekomposeConfigPath = FindChartSiblingFile(info.FullName, ".dekompose"),
            });
        }

        if (selectedFile is not null)
        {
            var match = Charts.FirstOrDefault(c => c.FullPath.Equals(selectedFile, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                ChartsList.SelectedItem = match;
                ChartsList.ScrollIntoView(match);
            }
        }

        UpdateChartButtons();
        UpdateSidebarCounts();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Returns the path of a sibling file named &lt;chartbase&gt;&lt;suffix&gt;.yaml/yml,
    /// or null if neither extension exists.
    /// Example: mychart-1.0.0.tgz + ".values" → mychart-1.0.0.values.yaml
    /// </summary>
    /// <summary>
    /// Reads chart metadata from the <c>_chart.yaml</c> embedded in a bundle zip.
    /// Returns (null, null, null) for bundles that pre-date this file.
    /// </summary>
    private static (string? chartName, string? chartVersion, string? createdAt) ReadChartYaml(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry("_chart.yaml");
            if (entry is null) return (null, null, null);
            using var reader = new System.IO.StreamReader(entry.Open());
            string? chartName = null, chartVersion = null, createdAt = null;
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (chartName is null && line.StartsWith("chartName:", StringComparison.OrdinalIgnoreCase))
                    chartName = line["chartName:".Length..].Trim();
                else if (chartVersion is null && line.StartsWith("chartVersion:", StringComparison.OrdinalIgnoreCase))
                    chartVersion = line["chartVersion:".Length..].Trim();
                else if (createdAt is null && line.StartsWith("createdAt:", StringComparison.OrdinalIgnoreCase))
                    createdAt = line["createdAt:".Length..].Trim();
                if (chartName is not null && chartVersion is not null && createdAt is not null) break;
            }
            return (chartName, chartVersion, createdAt);
        }
        catch
        {
            return (null, null, null); /* best-effort */
        }
    }

    /// <summary>
    /// Extracts the chart name from a Helm tgz filename, stripping the trailing version segment.
    /// E.g. "helm-mychart-1.2.0.tgz" → "helm-mychart"
    /// </summary>
    private static string ParseChartName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        stem = Path.GetFileNameWithoutExtension(stem); // strip .tar if present
        var idx = stem.LastIndexOf('-');
        return idx > 0 && idx < stem.Length - 1 && char.IsDigit(stem[idx + 1])
            ? stem[..idx]
            : stem;
    }

    /// <summary>
    /// Extracts the chart version from a Helm tgz filename using the standard naming convention
    /// &lt;chart-name&gt;-&lt;version&gt;.tgz. Looks for the last hyphen followed by a digit.
    /// </summary>
    private static string ParseChartVersion(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName); // strip .tgz
        stem = Path.GetFileNameWithoutExtension(stem);         // strip .tar if present
        var idx = stem.LastIndexOf('-');
        return idx > 0 && idx < stem.Length - 1 && char.IsDigit(stem[idx + 1])
            ? stem[(idx + 1)..]
            : string.Empty;
    }

    private static string? FindChartSiblingFile(string tgzPath, string suffix)
    {
        var dir = Path.GetDirectoryName(tgzPath)!;
        var baseName = Path.GetFileNameWithoutExtension(tgzPath);
        foreach (var ext in new[] { ".yaml", ".yml" })
        {
            var candidate = Path.Combine(dir, baseName + suffix + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string FormatFileSize(long bytes) =>
        bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            _ => $"{bytes / (1024.0 * 1024):F1} MB",
        };

    private void UpdateSidebarCounts()
    {
        static string Label(string name, int count) => count > 0 ? $"{name} ({count})" : name;

        SidebarChartsItem.Content = Label("Helm Charts", Charts.Count);
        SidebarBundlesItem.Content = Label("Compose Bundles", Projects.Count);
        SidebarProjectsItem.Content = Label("Projects", Deployments.Count);
        var containerCount = ContainerGroups.Sum(g => g.Containers.Count);
        SidebarContainersItem.Content = Label("Containers", containerCount);
        SidebarImagesItem.Content = Label("Images", Images.Count);
        SidebarVolumesItem.Content = Label("Volumes", Volumes.Count);
    }

    private void UpdateChartButtons()
    {
        var hasSelection = ChartsList.SelectedItem is ChartFileRow;
        ChartsDekomposeButton.IsEnabled = hasSelection;
        ChartsDeleteButton.IsEnabled = hasSelection;
        ChartsSetValuesButton.IsEnabled = hasSelection;
        ChartsSetDekomposeConfigButton.IsEnabled = hasSelection;

        // When nothing is selected, New is the call-to-action (green).
        // Once a chart is selected, Dekompose becomes the call-to-action (blue).
        ChartsNewButton.Tag = hasSelection ? null : "AccentPositive";
        ChartsDekomposeButton.Tag = hasSelection ? "AccentBlue" : null;
    }

    private void OnChartsSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateChartButtons();

    private void OnChartsOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = CrossposeEnvironment.HelmChartsDirectory;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open Helm charts folder.");
            MessageBox.Show(this, "Unable to open folder.\n\n" + ex.Message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnChartsNew(object sender, RoutedEventArgs e)
    {
        var window = new PickChartWindow { Owner = this };
        if (window.ShowDialog() == true)
        {
            _ = ShowChartsAsync();
            // Auto-select the just-pulled chart to nudge the user toward Dekompose
            if (window.PulledChartPath is not null)
            {
                var pulledName = Path.GetFileName(window.PulledChartPath);
                var match = Charts.FirstOrDefault(c => c.FileName == pulledName);
                ChartsList.SelectedItem = match ?? (Charts.Count > 0 ? Charts[0] : null);
            }
        }
    }

    private async void OnChartsDekompose(object sender, RoutedEventArgs e)
    {
        if (ChartsList.SelectedItem is not ChartFileRow row) return;
        var path = ResolveDekomposeGuiPath();
        var argList = new List<string> { "--chart", row.FullPath, "--compress", "--infra", "--remap-ports", "--auto-run" };
        if (row.ValuesFilePath is not null)
        {
            argList.Add("--values");
            argList.Add(row.ValuesFilePath);
        }
        if (row.DekomposeConfigPath is not null)
        {
            argList.Add("--dekompose-config");
            argList.Add(row.DekomposeConfigPath);
        }
        var process = LaunchAndTrack(
            "Crosspose Dekompose",
            path ?? "crosspose.dekompose.gui",
            useShell: path is null,
            args: argList.ToArray());

        if (process is null) return;

        // Wait for Dekompose to finish — redirect to Compose Bundles on success
        var exitCode = await Task.Run(() => { try { process.WaitForExit(); return process.ExitCode; } catch { return -1; } });
        if (exitCode == 0)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                SidebarSetup.SelectedItem = SidebarBundlesItem;
            });
        }
    }

    private void OnChartsSetValuesFile(object sender, RoutedEventArgs e)
    {
        if (ChartsList.SelectedItem is not ChartFileRow row) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select values file",
            Filter = "YAML files|*.yaml;*.yml|All files|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        var baseName = Path.GetFileNameWithoutExtension(row.FullPath);
        var dest = Path.Combine(CrossposeEnvironment.HelmChartsDirectory, baseName + ".values.yaml");
        File.Copy(dlg.FileName, dest, overwrite: true);
        _ = ShowChartsAsync();
    }

    private void OnChartsSetDekomposeConfig(object sender, RoutedEventArgs e)
    {
        if (ChartsList.SelectedItem is not ChartFileRow row) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select dekompose config",
            Filter = "Dekompose YAML|*.dekompose.yml;*.dekompose.yaml;*.yml;*.yaml|All files|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        var baseName = Path.GetFileNameWithoutExtension(row.FullPath);
        var dest = Path.Combine(CrossposeEnvironment.HelmChartsDirectory, baseName + ".dekompose.yml");
        File.Copy(dlg.FileName, dest, overwrite: true);
        _ = ShowChartsAsync();
    }

    private void OnChartsDelete(object sender, RoutedEventArgs e)
    {
        if (ChartsList.SelectedItem is not ChartFileRow row) return;
        if (MessageBox.Show($"Delete {row.FileName}?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            File.Delete(row.FullPath);
            _ = ShowChartsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete chart {Path}", row.FullPath);
        }
    }

    private void HideAllViews()
    {
        ContainersList.Visibility = Visibility.Collapsed;
        ImagesList.Visibility = Visibility.Collapsed;
        VolumesList.Visibility = Visibility.Collapsed;
        ProjectsPanel.Visibility = Visibility.Collapsed;
        DeploymentsList.Visibility = Visibility.Collapsed;
        ChartsList.Visibility = Visibility.Collapsed;
        PlaceholderText.Visibility = Visibility.Collapsed;
        ChartsToolbar.Visibility = Visibility.Collapsed;
        DefinitionsToolbar.Visibility = Visibility.Collapsed;
        DeploymentsToolbar.Visibility = Visibility.Collapsed;
        ContainersToolbar.Visibility = Visibility.Collapsed;
        ImagesToolbar.Visibility = Visibility.Collapsed;
        VolumesToolbar.Visibility = Visibility.Collapsed;
        HideViewOverlay();
    }

    private void ShowViewOverlay(string message)
    {
        ViewLoadingOverlay.Message = message;
        ViewLoadingOverlay.Visibility = Visibility.Visible;
    }

    private void HideViewOverlay() =>
        ViewLoadingOverlay.Visibility = Visibility.Collapsed;

    private List<ContainerRow> GetSelectedContainerRows() =>
        ContainerGroups.SelectMany(g => g.Containers).Where(c => c.IsSelected).ToList();

    private List<ImageRow> GetSelectedImageRows() =>
        Images.Where(i => i.IsSelected).ToList();

    private List<VolumeRow> GetSelectedVolumeRows() =>
        Volumes.Where(v => v.IsSelected).ToList();

    private HashSet<string> GetSelectedContainerIds()
    {
        return Dispatcher.Invoke(() =>
            ContainerGroups
                .SelectMany(g => g.Containers)
                .Where(c => c.IsSelected)
                .Select(c => c.UniqueId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private HashSet<string> GetSelectedImageKeys()
    {
        return Dispatcher.Invoke(() =>
            Images
                .Where(i => i.IsSelected)
                .Select(BuildImageKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private HashSet<string> GetSelectedVolumeKeys()
    {
        return Dispatcher.Invoke(() =>
            Volumes
                .Where(v => v.IsSelected)
                .Select(BuildVolumeKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private static string BuildImageKey(ImageRow row) =>
        $"{row.Platform}|{row.Name}|{row.Tag}|{row.Id}";

    private static string BuildImageIdentifier(ImageRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.Id)) return row.Id;
        if (!string.IsNullOrWhiteSpace(row.Name))
        {
            var tag = string.IsNullOrWhiteSpace(row.Tag) ? "latest" : row.Tag;
            return $"{row.Name}:{tag}";
        }
        return string.Empty;
    }

    private static string BuildVolumeKey(VolumeRow row) =>
        $"{row.Platform}|{row.Name}";

    private void UpdateContainerButtons()
    {
        var hasSelection = ContainerGroups.SelectMany(g => g.Containers).Any(c => c.IsSelected);
        ContainersStartButton.IsEnabled = hasSelection;
        ContainersStopButton.IsEnabled = hasSelection;
        ContainersDetailsButton.IsEnabled = hasSelection;
        ContainersDeleteButton.IsEnabled = hasSelection;
    }

    private void UpdateImageButtons()
    {
        var hasSelection = Images.Any(i => i.IsSelected);
        ImagesPruneButton.IsEnabled = true;
        ImagesDeleteButton.IsEnabled = hasSelection;
    }

    private void UpdateVolumeButtons()
    {
        var hasSelection = Volumes.Any(v => v.IsSelected);
        VolumesDeleteButton.IsEnabled = hasSelection;
        VolumesPruneButton.IsEnabled = true;
        VolumesInspectButton.IsEnabled = hasSelection;
    }

    private string GetCurrentView()
    {
        if (SidebarSetup.SelectedItem is ListBoxItem si && si.IsSelected) return si.Tag?.ToString() ?? string.Empty;
        if (SidebarRuntime.SelectedItem is ListBoxItem ri && ri.IsSelected) return ri.Tag?.ToString() ?? string.Empty;
        return string.Empty;
    }

    private Task ShowPlaceholderAsync(string viewName)
    {
        HideAllViews();
        ViewTitle.Text = viewName;
        InfoText = viewName switch
        {
            "Compose Bundles" => "Manage saved compose bundles ready for deployment.",
            "Projects" => "Review and deploy compose outputs.",
            "Volumes" => "View and manage combined container volumes from Docker and Podman..",
            "Images" => "View and manage combined container images from Docker and Podman.",
            _ => $"{viewName} view not implemented yet."
        };
        PlaceholderText.Visibility = Visibility.Visible;
        PlaceholderText.Text = $"{viewName} view not implemented yet.";
        return Task.CompletedTask;
}
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static IReadOnlyList<ContainerProcessInfo> ParseDockerTable(string combinedOutput)
    {
        const string dockerHeader = "=== containers (docker) ===";
        const string podmanHeader = "=== containers (podman) ===";

        var dockerSectionStart = combinedOutput.IndexOf(dockerHeader, StringComparison.OrdinalIgnoreCase);
        if (dockerSectionStart < 0) return Array.Empty<ContainerProcessInfo>();

        dockerSectionStart += dockerHeader.Length;
        var dockerSectionEnd = combinedOutput.IndexOf(podmanHeader, dockerSectionStart, StringComparison.OrdinalIgnoreCase);
        if (dockerSectionEnd < 0) dockerSectionEnd = combinedOutput.Length;

        var dockerSection = combinedOutput[dockerSectionStart..dockerSectionEnd];
        var lines = dockerSection.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length <= 1) return Array.Empty<ContainerProcessInfo>();

        var list = new List<ContainerProcessInfo>();
        for (int i = 1; i < lines.Length; i++)
        {
            var parts = Regex.Split(lines[i].Trim(), "\\s{2,}").Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            if (parts.Length < 6) continue;

            var id = parts[0];
            var image = parts[1];
            var statusFull = parts[4];
            var state = statusFull.Split(' ')[0];
            var ports = parts.Length > 5 ? parts[5] : string.Empty;
            var name = parts[^1];

            list.Add(new ContainerProcessInfo(
                Platform: "docker",
                Id: id,
                Name: name,
                Image: image,
                Status: statusFull,
                State: state,
                Ports: ports,
                Project: null,
                HostPlatform: "win"));
        }

        return list;
    }

        private static ContainerExitState DetermineExitState(IContainerProcess info)
        {
            if (info is null) return ContainerExitState.Unknown;
            if (info.IsRunning) return ContainerExitState.Running;
            var state = info.State?.Trim().ToLowerInvariant() ?? string.Empty;
            if (state == "exited")
            {
                if (TryParseExitCode(info.Status, out var code))
                {
                    return code == 0 ? ContainerExitState.ExitedSuccess : ContainerExitState.ExitedFailure;
                }

                return ContainerExitState.ExitedUnknown;
            }

            return ContainerExitState.Unknown;
        }

        private static bool TryParseExitCode(string status, out int code)
        {
            code = 0;
            if (string.IsNullOrWhiteSpace(status)) return false;
            var match = Regex.Match(status, @"\((\-?\d+)\)");
            if (!match.Success) return false;
            return int.TryParse(match.Groups[1].Value, out code);
        }

    private async void OnSidebarSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender == SidebarSetup && SidebarSetup.SelectedItem != null)
        {
            SidebarRuntime.SelectionChanged -= OnSidebarSelectionChanged;
            SidebarRuntime.SelectedItem = null;
            SidebarRuntime.SelectionChanged += OnSidebarSelectionChanged;
        }
        else if (sender == SidebarRuntime && SidebarRuntime.SelectedItem != null)
        {
            SidebarSetup.SelectionChanged -= OnSidebarSelectionChanged;
            SidebarSetup.SelectedItem = null;
            SidebarSetup.SelectionChanged += OnSidebarSelectionChanged;
        }
        await RefreshCurrentViewAsync(true);
    }

    private void OnLogClearRequested(object sender, EventArgs e)
    {
        _logStore.Clear();
        OnPropertyChanged(nameof(LogOutput));
    }

    private void OnLearnMore(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open Learn More link {Link}", e.Uri);
        }
        e.Handled = true;
    }

    private void OnQuitClick(object sender, RoutedEventArgs e) => Close();

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        // On the Containers view, nudge podman to re-run healthchecks for any
        // unhealthy containers before fetching the updated list.  podman's
        // healthcheck timer doesn't fire inside crosspose-data (no systemd), so
        // without this the status would never recover after a transient failure.
        if (GetCurrentView() == "Containers")
            await NudgePodmanHealthchecksAsync();

        await RefreshCurrentViewAsync(true);
    }

    /// <summary>
    /// Runs <c>podman healthcheck run</c> for every podman container currently
    /// showing as "unhealthy" so the next <c>podman ps</c> reflects the result.
    /// Runs all checks in parallel with a 15-second timeout (best-effort).
    /// </summary>
    private async Task NudgePodmanHealthchecksAsync()
    {
        var unhealthyNames = AllContainers
            .Where(r => !r.IsPulling &&
                        r.Platform.Contains("podman", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.Health, "unhealthy", StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Id)   // Id holds the container name (not the short hash)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (unhealthyNames.Count == 0) return;

        _logger.LogInformation("Nudging healthcheck for {Count} unhealthy podman container(s): {Names}",
            unhealthyNames.Count, string.Join(", ", unhealthyNames));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await Task.WhenAll(unhealthyNames.Select(name =>
                _podmanRunner.ExecAsync(["healthcheck", "run", name], cancellationToken: cts.Token)));
        }
        catch (OperationCanceledException) { /* timeout is fine — result lands on next refresh */ }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error nudging podman healthchecks");
        }
    }

    private void OnProjectsNew(object sender, RoutedEventArgs e)
    {
        // Compose bundles are created via Dekompose from a Helm chart.
        // Navigate the user to Helm Charts to pull and Dekompose from there.
        SidebarSetup.SelectedItem = SidebarChartsItem;
    }

    private void OnProjectsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedProjectEntry = ProjectsListView.SelectedItem as ProjectEntry;
        UpdateProjectButtons();
    }

    private void UpdateProjectButtons()
    {
        var hasSelection = _selectedProjectEntry != null;
        ProjectsDeleteProjectButton.IsEnabled = hasSelection;
        ProjectsDeployButton.IsEnabled = hasSelection;
    }

    private void UpdateDeploymentButtons()
    {
        var hasSelection = _selectedDeploymentRow != null;
        DeploymentsUpButton.IsEnabled = hasSelection;
        DeploymentsDownButton.IsEnabled = hasSelection;
        DeploymentsRestartButton.IsEnabled = hasSelection;
        DeploymentsStopButton.IsEnabled = hasSelection;
        DeploymentsStartButton.IsEnabled = hasSelection;
        DeploymentsRemoveButton.IsEnabled = hasSelection;
    }

    private void OnProjectsOpen(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = CrossposeEnvironment.OutputDirectory;
            Directory.CreateDirectory(folder);
            _logger.LogInformation("Opening compose bundles folder {Folder}", folder);
            Process.Start("explorer.exe", $"\"{folder}\"");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open compose bundles folder {Folder}", CrossposeEnvironment.OutputDirectory);
            MessageBox.Show(this, "Unable to open folder.\n\n" + ex.Message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnProjectsDeploy(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectEntry is null)
        {
            MessageBox.Show(this, "Select a compose definition first.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var entry = _selectedProjectEntry;
            var deploymentResult = await PrepareDeploymentAsync(entry);
            var deploymentPath = deploymentResult.TargetPath;
            _logger.LogInformation("Prepared deployment at {DeploymentPath} from {Source}", deploymentPath, entry.FullPath);

            if (Crosspose.Core.Kubernetes.KubernetesBundle.IsBundle(deploymentPath))
            {
                var row = CreateDeploymentRow(deploymentPath);
                if (row is not null)
                {
                    row.Project = entry.Name;
                    row.Version = entry.Version;
                    await ExecuteKubernetesActionAsync(row, ComposeAction.Up);
                }
                await RefreshCurrentViewAsync(true);
                return;
            }

            IReadOnlyDictionary<string, string> bundleEnv = new Dictionary<string, string>();
            if (entry.Bundle is { } manifest)
            {
                bundleEnv = Crosspose.Core.Bundles.BundleSecrets.WriteTo(manifest, deploymentPath);
                _logStore.Write($"[bundle] {manifest.Name}: secrets ready ({manifest.Secrets.Count})");
                var notSignedIn = await Crosspose.Core.Bundles.BundleRunner.SignInAsync(manifest, _doctorRunner, _logger, Directory.GetFiles(deploymentPath, "*.windows.yml").Length > 0);
                if (notSignedIn.Count > 0)
                {
                    MessageBox.Show(this, $"Sign in to {string.Join(", ", notSignedIn)} first (for Azure Container Registry: run 'az login'), then choose Deploy again.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            var hookRunner = new ProcessRunner(_loggerFactory.CreateLogger<ProcessRunner>())
            {
                OutputHandler = line => Dispatcher.InvokeAsync(() => { _logStore.Write(Crosspose.Core.Bundles.BundleRunner.Mask(line, bundleEnv)); OnPropertyChanged(nameof(LogOutput)); })
            };
            List<string> failures;
            string label;
            if (entry.Bundle is { Deploy: not null } deployBundle)
            {
                _logStore.Write($"[bundle] {deployBundle.Name}: running its deploy step in place of compose up");
                OnPropertyChanged(nameof(LogOutput));
                var deployed = await Crosspose.Core.Bundles.BundleRunner.RunDeployAsync(deployBundle, bundleEnv, hookRunner, _logger);
                _logStore.Write($"[bundle] {deployed.Name}: {(deployed.Succeeded ? "passed" : $"failed (exit {deployed.ExitCode})")}");
                OnPropertyChanged(nameof(LogOutput));
                failures = deployed.Succeeded ? new List<string>() : new List<string> { $"Deploy step '{deployed.Name}' failed (exit {deployed.ExitCode}). See Logs." };
                label = $"deploy @ {DateTime.Now:t}";
            }
            else
            {
                // Don't pass ProjectName — let ComposeProjectLoader derive it from the
                // deployment directory name. This ensures consistent naming between deploy
                // and subsequent Up actions.
                var request = new ComposeExecutionRequest(
                    deploymentPath,
                    ComposeAction.Up,
                    Detached: true);

                var result = await _composeOrchestrator.ExecuteAsync(request);
                AppendComposeLog(result);
                if (result.PortProxyFixRequired)
                {
                    LaunchDoctorElevatedForAutoFix();
                }
                failures = CollectComposeFailures(result);
                label = $"up @ {DateTime.Now:t}";
            }

            DeploymentMetadataStore.Update(deploymentPath, metadata =>
            {
                metadata.LastAction = label;
                metadata.Project = entry.Name;
                metadata.ChartVersion = entry.Version;
            });

            var hookNote = string.Empty;
            if (failures.Count == 0 && entry.Bundle is { } withHooks && withHooks.Hooks.PostUp.Count > 0)
            {
                _logStore.Write($"[bundle] running {withHooks.Hooks.PostUp.Count} post-up step(s)");
                var hooks = await Crosspose.Core.Bundles.BundleRunner.RunPostUpAsync(withHooks, bundleEnv, hookRunner, _logger);
                foreach (var h in hooks) _logStore.Write($"[bundle] {h.Name}: {(h.Succeeded ? "passed" : $"failed (exit {h.ExitCode})")}");
                OnPropertyChanged(nameof(LogOutput));
                var failed = hooks.FirstOrDefault(h => !h.Succeeded);
                if (failed is not null || hooks.Count < withHooks.Hooks.PostUp.Count) failures.Add($"Post-up step '{failed?.Name}' failed. See Logs.");
                else hookNote = $" {hooks.Count} post-up step(s) passed.";
            }
            if (failures.Count > 0)
            {
                var separator = Environment.NewLine + Environment.NewLine;
                var message = $"Compose deployment completed with errors:{Environment.NewLine}{Environment.NewLine}{string.Join(separator, failures)}{Environment.NewLine}{Environment.NewLine}See Logs for additional details.";
                MessageBox.Show(this, message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                MessageBox.Show(this, $"Deployment '{entry.Name}' prepared and launched successfully.{hookNote}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            // Navigate to Projects view so the user can see the running deployment
            SidebarRuntime.SelectedItem = SidebarProjectsItem;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Compose action failed for {Path}", _selectedProjectEntry.FullPath);
            MessageBox.Show(this, "Compose action failed.\n\n" + ex.Message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnProjectsDeleteProject(object sender, RoutedEventArgs e)
    {
        if (_selectedProjectEntry == null) return;
        try
        {
            var targetName = _selectedProjectEntry.Name;

            // Ensure any running deployments for this project are torn down first.
            var relatedDeployments = Deployments
                .Where(d => d.Project.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var deployment in relatedDeployments)
            {
                await ExecuteDeploymentActionAsync(deployment, ComposeAction.Stop);
                await ExecuteDeploymentActionAsync(deployment, ComposeAction.Down);
            }

            var toDelete = Projects.Where(p => p.Name.Equals(targetName, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var entry in toDelete)
            {
                if (File.Exists(entry.FullPath))
                {
                    File.Delete(entry.FullPath);
                }
                Projects.Remove(entry);
            }

            foreach (var dep in relatedDeployments)
            {
                Deployments.Remove(dep);
            }

            _selectedProjectEntry = null;
            UpdateProjectButtons();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete project {Project}", _selectedProjectEntry?.FullPath);
            MessageBox.Show(this, "Failed to delete project: " + ex.Message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnContainersStart(object sender, RoutedEventArgs e)
    {
        var targets = GetSelectedContainerRows().Where(c => !c.IsRunning).ToList();
        foreach (var row in targets)
        {
            var ok = await _combinedRunner.StartContainerAsync(row.UniqueId);
            if (ok)
            {
                row.IsRunning = true;
            }
        }
    }

    private async void OnContainersStop(object sender, RoutedEventArgs e)
    {
        var targets = GetSelectedContainerRows().Where(c => c.IsRunning).ToList();
        foreach (var row in targets)
        {
            var ok = await _combinedRunner.StopContainerAsync(row.UniqueId);
            if (ok)
            {
                row.IsRunning = false;
            }
        }
    }

    private void OnContainerPortsClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not TextBlock textBlock) return;
        var portsDescription = textBlock.Text;
        if (string.IsNullOrWhiteSpace(portsDescription)) return;

        if (!TryExtractHostEndpoint(portsDescription, out var host, out var port))
        {
            _logger.LogDebug("Unable to parse exposed port from '{Ports}'", portsDescription);
            return;
        }

        var safeHost = NormalizeHostForLaunch(host);
        var target = $"http://{safeHost}:{port}";
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch browser for {Target}", target);
            MessageBox.Show(this, $"Unable to open {target}.{Environment.NewLine}{Environment.NewLine}{ex.Message}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool TryExtractHostEndpoint(string description, out string host, out int port)
    {
        host = "localhost";
        port = 0;
        if (string.IsNullOrWhiteSpace(description)) return false;

        var parts = description
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToList();
        if (parts.Count == 0) return false;

        var token = parts.FirstOrDefault(part => part.Contains("->", StringComparison.Ordinal)) ?? parts.First();

        if (string.IsNullOrWhiteSpace(token)) return false;

        var arrowIndex = token.IndexOf("->", StringComparison.Ordinal);
        if (arrowIndex > 0)
        {
            token = token[..arrowIndex].Trim();
        }

        var protocolIndex = token.IndexOf('/', StringComparison.Ordinal);
        if (protocolIndex > 0)
        {
            token = token[..protocolIndex];
        }

        // IPv6 in [::1]:8080 form
        if (token.StartsWith("[", StringComparison.Ordinal))
        {
            var close = token.IndexOf("]:", StringComparison.Ordinal);
            if (close > 1 && close + 2 < token.Length)
            {
                var hostPart = token[1..close];
                var portPart = token[(close + 2)..];
                if (int.TryParse(portPart, out port))
                {
                    host = hostPart;
                    return true;
                }
            }

            return false;
        }

        var colonIndex = token.LastIndexOf(':');
        if (colonIndex < 0)
        {
            if (int.TryParse(token, out port))
            {
                host = "localhost";
                return true;
            }
            return false;
        }

        var left = token[..colonIndex];
        var right = token[(colonIndex + 1)..];

        if (string.Equals(left.Trim(), "*", StringComparison.Ordinal))
        {
            return false;
        }

        // Format hostIp:hostPort or hostname:hostPort (docker)
        if (IsLikelyHost(left) && int.TryParse(right, out port))
        {
            host = left;
            return true;
        }

        // Format hostPort:containerPort (podman formatter)
        if (int.TryParse(left, out port))
        {
            return true;
        }

        return false;
    }

    private static bool IsLikelyHost(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (trimmed == "*") return false;
        if (trimmed.Equals("0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("::", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.Any(ch => char.IsLetter(ch) || ch == '.' || ch == ':');
    }

    private static string NormalizeHostForLaunch(string host)
    {
        if (string.IsNullOrWhiteSpace(host) ||
            host == "*" ||
            host.Equals("0.0.0.0", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("::", StringComparison.OrdinalIgnoreCase))
        {
            return "localhost";
        }

        var trimmed = host.Trim();
        trimmed = trimmed.Trim('[', ']');
        return trimmed.Contains(':') ? $"[{trimmed}]" : trimmed;
    }

    private async void OnContainersDelete(object sender, RoutedEventArgs e)
    {
        var targets = GetSelectedContainerRows();
        if (targets.Count == 0) return;

        var failures = new List<string>();
        foreach (var row in targets)
        {
            try
            {
                var ok = await _combinedRunner.RemoveContainerAsync(row.UniqueId);
                if (!ok)
                {
                    failures.Add(row.Id);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete container {Container}", row.Id);
                failures.Add($"{row.Id}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            MessageBox.Show(this, $"Failed to delete containers:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshCurrentViewAsync(true);
    }

    private bool _initialContainerHandled;

    private void OpenInitialContainer()
    {
        if (_initialContainerHandled || App.InitialContainer is not { } name) return;
        _initialContainerHandled = true;
        var row = AllContainers.FirstOrDefault(r => string.Equals(r.Id, name, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            _logger.LogWarning("event=gui.container_unknown container={Container}", name);
            return;
        }
        var details = new ContainerDetailsWindow(row, _loggerFactory, _logStore, _combinedRunner, _composeOrchestrator) { Owner = this };
        if (GuiSnapshot.IsActive)
        {
            GuiSnapshot.Hide(details);
            GuiSnapshot.Target = details;
        }
        details.Show();
        if (App.InitialTab is { } tab && !details.SelectTab(tab))
            _logger.LogWarning("event=gui.tab_unknown tab={Tab}", tab);
    }

    private void OnContainersDetails(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedContainerRows().FirstOrDefault();
        if (row is null) return;
        var details = new ContainerDetailsWindow(row, _loggerFactory, _logStore, _combinedRunner, _composeOrchestrator) { Owner = this };
        details.Show();
    }

    private void OnContainerSelectionChanged(object? sender, RoutedEventArgs e) => UpdateContainerButtons();
    private void OnContainersSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ContainersList.SelectedItem is ContainerRow row)
        {
            if (!row.IsSelected)
            {
                row.IsSelected = true;
            }
        }
        UpdateContainerButtons();
    }
    private void OnImageSelectionChanged(object? sender, RoutedEventArgs e) => UpdateImageButtons();
    private void OnVolumeSelectionChanged(object? sender, RoutedEventArgs e) => UpdateVolumeButtons();

    private void OnImagesSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateImageButtons();

    private void OnVolumesSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateVolumeButtons();

    private async void OnImagesDelete(object sender, RoutedEventArgs e)
    {
        var targets = GetSelectedImageRows();
        if (targets.Count == 0) return;

        var failures = new List<string>();
        foreach (var row in targets)
        {
            var identifier = BuildImageIdentifier(row);
            if (string.IsNullOrWhiteSpace(identifier))
            {
                failures.Add($"{row.Name} (no identifier)");
                continue;
            }

            try
            {
                var ok = await _combinedRunner.RemoveImageAsync($"{row.Platform}:{identifier}");
                if (!ok)
                {
                    failures.Add($"{row.Name}:{row.Tag}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete image {Image}", row.Name);
                failures.Add($"{row.Name}:{row.Tag} -> {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            MessageBox.Show(this, $"Failed to delete images:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshCurrentViewAsync(true);
    }

    private async void OnVolumesDelete(object sender, RoutedEventArgs e)
    {
        var targets = GetSelectedVolumeRows();
        if (targets.Count == 0) return;

        var failures = new List<string>();
        foreach (var row in targets)
        {
            if (string.IsNullOrWhiteSpace(row.Name))
            {
                failures.Add("(unnamed volume)");
                continue;
            }

            try
            {
                var ok = await _combinedRunner.RemoveVolumeAsync($"{row.Platform}:{row.Name}");
                if (!ok)
                {
                    failures.Add(row.Name);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete volume {Volume}", row.Name);
                failures.Add($"{row.Name}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            MessageBox.Show(this, $"Failed to delete volumes:{Environment.NewLine}{string.Join(Environment.NewLine, failures)}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshCurrentViewAsync(true);
    }

    private async void OnImagesPull(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "This will remove all images not referenced by any container (across Docker and Podman).\n\nContinue?",
            "Prune Unused Images",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var ok = await _combinedRunner.PruneImagesAsync();
            if (!ok)
            {
                MessageBox.Show(this, "One or more platforms reported an error while pruning images.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prune images");
            MessageBox.Show(this, $"Failed to prune images: {ex.Message}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshCurrentViewAsync(true);
    }

    private async void OnVolumesPrune(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "This will remove all volumes not referenced by any container (across Docker and Podman).\n\nContinue?",
            "Prune Unused Volumes",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var ok = await _combinedRunner.PruneVolumesAsync();
            if (!ok)
            {
                MessageBox.Show(this, "One or more platforms reported an error while pruning volumes.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prune volumes");
            MessageBox.Show(this, $"Failed to prune volumes: {ex.Message}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshCurrentViewAsync(true);
    }
    private void OnVolumesInspect(object sender, RoutedEventArgs e) => NotifyNotImplemented("Volume inspect");

    private void NotifyNotImplemented(string capability)
    {
        MessageBox.Show(this, $"{capability} is not available yet.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private Task<DefinitionDeploymentResult> PrepareDeploymentAsync(ProjectEntry entry)
    {
        var request = new DefinitionDeploymentRequest
        {
            BaseDirectory = CrossposeEnvironment.DeploymentDirectory,
            ProjectName = entry.Bundle?.Name ?? DefinitionDeploymentService.ProjectNameFromBundle(entry.FullPath),
            ChartVersion = entry.Version,
            SourcePath = entry.FullPath,
            ReplaceExisting = true
        };
        return _deploymentService.PrepareAsync(request);
    }

    private async Task ExecuteDeploymentActionAsync(DeploymentRow row, ComposeAction action)
    {
        if (IsKubernetesProject(row))
        {
            await ExecuteKubernetesActionAsync(row, action);
            return;
        }
        if (action == ComposeAction.Up)
        {
            _pullLayers.Clear();
            _pullingProject = row.Project;
            await Dispatcher.InvokeAsync(() =>
            {
                _pullPlaceholder = CreatePullPlaceholder(row.Project);
                AllContainers.Add(_pullPlaceholder);
            });
        }

        ComposeExecutionResult? executionResult = null;
        try
        {
            var request = new ComposeExecutionRequest(
                SourcePath: row.FullPath,
                Action: action,
                Detached: action == ComposeAction.Up);

            executionResult = await _composeOrchestrator.ExecuteAsync(request);
            AppendComposeLog(executionResult);

            if (action == ComposeAction.Up && executionResult.PortProxyFixRequired)
            {
                LaunchDoctorElevatedForAutoFix();
            }

            var label = $"{action.ToCommand()} @ {DateTime.Now:t}";
            row.LastAction = label;
            row.LastUpdated = DateTime.Now.ToString("g");
            DeploymentMetadataStore.Update(row.FullPath, metadata =>
            {
                metadata.LastAction = label;
                metadata.Project = row.Project;
                metadata.ChartVersion = row.Version;
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Compose action {Action} failed for deployment {Path}", action, row.FullPath);
            MessageBox.Show(this, $"Compose action '{action.ToCommand()}' failed.\n\n{ex.Message}", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            // Don't clear _pullingProject here — compose up -d returns immediately while
            // Docker/Podman continues pulling in the background. Keep the placeholder until
            // RefreshContainersInternal sees real containers appear for this project.
        }

        if (executionResult is not null)
        {
            var failures = CollectComposeFailures(executionResult);
            if (failures.Count > 0)
            {
                var separator = Environment.NewLine + Environment.NewLine;
                var message = $"Compose action '{action.ToCommand()}' completed with errors:{Environment.NewLine}{Environment.NewLine}{string.Join(separator, failures)}{Environment.NewLine}{Environment.NewLine}See Logs for additional details.";
                MessageBox.Show(this, message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        await RefreshCurrentViewAsync(true);
    }

    private Task RunDeploymentActionAsync(ComposeAction action)
    {
        return _selectedDeploymentRow is null
            ? Task.CompletedTask
            : ExecuteDeploymentActionAsync(_selectedDeploymentRow, action);
    }

    private async void OnDeploymentsUp(object sender, RoutedEventArgs e) =>
        await RunDeploymentActionAsync(ComposeAction.Up);

    private async void OnDeploymentsDown(object sender, RoutedEventArgs e) =>
        await RunDeploymentActionAsync(ComposeAction.Down);

    private async void OnDeploymentsRestart(object sender, RoutedEventArgs e) =>
        await RunDeploymentActionAsync(ComposeAction.Restart);

    private async void OnDeploymentsStop(object sender, RoutedEventArgs e) =>
        await RunDeploymentActionAsync(ComposeAction.Stop);

    private async void OnDeploymentsStart(object sender, RoutedEventArgs e) =>
        await RunDeploymentActionAsync(ComposeAction.Start);

    private async void OnDeploymentsRemove(object sender, RoutedEventArgs e)
    {
        if (_selectedDeploymentRow is null) return;
        var row = _selectedDeploymentRow;

        // Attempt to stop and remove any running containers before deleting files.
        await ExecuteDeploymentActionAsync(row, ComposeAction.Stop);
        await ExecuteDeploymentActionAsync(row, ComposeAction.Down);

        try
        {
            if (Directory.Exists(row.FullPath))
            {
                Directory.Delete(row.FullPath, recursive: true);
                _logger.LogInformation("Removed deployment at {Path}", row.FullPath);
            }
            Deployments.Remove(row);
            _selectedDeploymentRow = null;
            UpdateDeploymentButtons();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to remove deployment {Project} {Version}", row.Project, row.Version);
            MessageBox.Show(this, "Failed to remove deployment.\n\n" + ex.Message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnDeploymentsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedDeploymentRow = DeploymentsList.SelectedItem as DeploymentRow;
        UpdateDeploymentButtons();
        _selectedPodName = null;
        KubernetesPodLog.Text = string.Empty;
        KubernetesPodLogTitle.Text = "Logs: select a pod";
        _ = RefreshKubernetesPodsAsync();
    }

    private void OnDeploymentsOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var target = _selectedDeploymentRow?.FullPath ?? CrossposeEnvironment.DeploymentDirectory;
            Directory.CreateDirectory(target);
            Process.Start("explorer.exe", $"\"{target}\"");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open deployments folder.");
            MessageBox.Show(this, "Unable to open deployments folder.\n\n" + ex.Message, "Crosspose", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnPullLogWrite(string line)
    {
        if (_pullingProject is null) return;
        var match = PullProgressRegex.Match(line);
        if (!match.Success) return;

        var layerId = match.Groups[1].Value.ToLowerInvariant();
        if (!double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var current)) return;
        if (!double.TryParse(match.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var total)) return;

        current = ToBytes(current, match.Groups[3].Value);
        total = ToBytes(total, match.Groups[5].Value);
        _pullLayers[layerId] = (current, total);

        var totalCurrent = _pullLayers.Values.Sum(v => v.Current);
        var totalTotal = _pullLayers.Values.Sum(v => v.Total);
        var progress = totalTotal > 0 ? totalCurrent / totalTotal * 100.0 : -1.0;
        var bytesText = totalTotal > 0 ? $"{FormatBytes(totalCurrent)} / {FormatBytes(totalTotal)}" : "";

        Dispatcher.BeginInvoke(() =>
        {
            if (_pullPlaceholder is null) return;
            _pullPlaceholder.PullProgress = progress;
            if (!string.IsNullOrEmpty(bytesText)) _pullPlaceholder.Image = bytesText;
        });
    }

    private static double ToBytes(double value, string unit) => unit.ToUpperInvariant() switch
    {
        "KB" => value * 1024,
        "MB" => value * 1024 * 1024,
        "GB" => value * 1024 * 1024 * 1024,
        "TB" => value * 1024 * 1024 * 1024 * 1024,
        _ => value
    };

    private static string FormatBytes(double bytes)
    {
        if (bytes >= 1_073_741_824) return $"{bytes / 1_073_741_824:F1} GB";
        if (bytes >= 1_048_576) return $"{bytes / 1_048_576:F0} MB";
        if (bytes >= 1024) return $"{bytes / 1024:F0} KB";
        return $"{bytes:F0} B";
    }

    private ContainerRow CreatePullPlaceholder(string project)
    {
        var totalCurrent = _pullLayers.Values.Sum(v => v.Current);
        var totalTotal = _pullLayers.Values.Sum(v => v.Total);
        var placeholder = new ContainerRow
        {
            Id = "Pulling images...",
            Image = totalTotal > 0 ? $"{FormatBytes(totalCurrent)} / {FormatBytes(totalTotal)}" : "",
            Project = project,
            State = "pulling",
            IsPulling = true,
            PullProgress = totalTotal > 0 ? totalCurrent / totalTotal * 100.0 : -1,
        };
        return placeholder;
    }

    private void AppendComposeLog(ComposeExecutionResult result)
    {
        if (result.DockerResult is not null)
        {
            _logStore.Write("[docker compose]");
            if (!string.IsNullOrWhiteSpace(result.DockerResult.Result.StandardOutput))
            {
                _logStore.Write(result.DockerResult.Result.StandardOutput.TrimEnd());
            }
            if (!string.IsNullOrWhiteSpace(result.DockerResult.Result.StandardError))
            {
                _logStore.Write(result.DockerResult.Result.StandardError.TrimEnd());
            }
        }

        if (result.PodmanResult is not null)
        {
            _logStore.Write("[podman compose]");
            if (!string.IsNullOrWhiteSpace(result.PodmanResult.Result.StandardOutput))
            {
                _logStore.Write(result.PodmanResult.Result.StandardOutput.TrimEnd());
            }
            if (!string.IsNullOrWhiteSpace(result.PodmanResult.Result.StandardError))
            {
                _logStore.Write(result.PodmanResult.Result.StandardError.TrimEnd());
            }
        }

        if (!result.HasAnyOutput)
        {
            _logStore.Write("[compose] No compose files were found for the selected definition.");
        }

        OnPropertyChanged(nameof(LogOutput));
    }

    private readonly List<ProjectEntry> _openedBundles = new();

    /// <summary>Adds a bundle folder (crosspose-bundle.yml, or just compose files) to Compose Bundles.</summary>
    private ProjectEntry? OpenBundle(string folder, bool select = true)
    {
        var root = Crosspose.Core.Bundles.BundleManifest.FindRoot(folder, 0) ?? folder;
        var manifest = Crosspose.Core.Bundles.BundleManifest.Load(root);
        var compose = manifest?.ComposeDirectory ?? root;
        if (!Directory.Exists(compose) || Directory.GetFiles(compose, "docker-compose*.yml").Length == 0)
        {
            _logger.LogWarning("event=gui.bundle.no_compose folder={Folder}", compose);
            MessageBox.Show(this, $"No docker-compose files found in {compose}.", "Crosspose", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        _openedBundles.RemoveAll(b => b.FullPath.Equals(compose, StringComparison.OrdinalIgnoreCase));
        var entry = new ProjectEntry
        {
            Name = manifest?.Name ?? new DirectoryInfo(root).Name,
            Version = manifest?.Version ?? DefinitionDeploymentService.ChartVersionIn(compose) ?? string.Empty,
            Created = Directory.GetLastWriteTime(compose).ToString("g"),
            FullPath = compose,
            LastWriteTime = Directory.GetLastWriteTime(compose),
            FileCount = Directory.GetFiles(compose, "docker-compose*.yml").Length,
            Bundle = manifest
        };
        _openedBundles.Add(entry);
        _logger.LogInformation("event=gui.bundle.opened name={Name} compose={Compose} manifest={HasManifest}", entry.Name, compose, manifest is not null);
        if (select) _ = ShowOpenedBundleAsync(entry);
        return entry;
    }

    private async Task ShowOpenedBundleAsync(ProjectEntry entry)
    {
        SidebarSetup.SelectedItem = SidebarBundlesItem;
        await RefreshCurrentViewAsync(true);
        var match = Projects.FirstOrDefault(p => p.FullPath.Equals(entry.FullPath, StringComparison.OrdinalIgnoreCase));
        if (match is not null) { ProjectsListView.SelectedItem = match; _selectedProjectEntry = match; UpdateProjectButtons(); }
        var distros = await _doctorRunner.RunAsync("wsl", "-l -q");
        if (!distros.StandardOutput.Replace("\0", string.Empty).Contains(CrossposeEnvironment.WslDistro, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("event=gui.bundle.host_not_ready distro={Distro} action=open_doctor", CrossposeEnvironment.WslDistro);
            OnDoctorClick(this, new RoutedEventArgs());
        }
    }

    private void OnOpenBundleClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Open a bundle folder (crosspose-bundle.yml or docker-compose files)" };
        if (dlg.ShowDialog(this) == true) OpenBundle(dlg.FolderName);
    }

    private void OnDoctorClick(object sender, RoutedEventArgs e)
    {
        var path = ResolveDoctorGuiPath();
        _logger.LogInformation("Launching Crosspose Doctor GUI at {Path}", path ?? "(PATH lookup)");
        LaunchOrNotify("Crosspose Doctor", path ?? "crosspose.doctor.gui", useShell: path is null);
    }

    private void OnDekomposeClick(object sender, RoutedEventArgs e)
    {
        var path = ResolveDekomposeGuiPath();
        _logger.LogInformation("Launching Crosspose Dekompose GUI at {Path}", path ?? "(PATH lookup)");
        LaunchOrNotify(
            "Crosspose Dekompose",
            path ?? "crosspose.dekompose.gui",
            useShell: path is null,
            args: new[] { "--compress", "--infra", "--remap-ports" });
    }

    private void OnDockerDesktopClick(object sender, RoutedEventArgs e)
    {
        var path = ResolveDockerDesktopPath();
        LaunchOrNotify("Docker Desktop", path ?? "docker-desktop", useShell: path is null);
    }

    private void OnPodmanDesktopClick(object sender, RoutedEventArgs e) =>
        MessageBox.Show(
            "Podman Desktop is not supported in Crosspose.\n\n" +
            "Podman for Windows cannot connect to a remote backend (such as the Podman machine running in WSL), " +
            "so Windows-side container management is not possible through Podman Desktop.\n\n" +
            "Crosspose drives Podman directly inside WSL instead.",
            "Podman Desktop — Not Supported",
            MessageBoxButton.OK,
            MessageBoxImage.Information);

    private void OnLogViewClick(object sender, RoutedEventArgs e)
    {
        var logWindow = new LogWindow(_logStore) { Owner = this };
        logWindow.Show();
    }

    public string ThemeMenuHeader => App.IsDarkMode ? "Enable _Light Mode" : "Enable _Dark Mode";

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        App.ToggleTheme();
        OnPropertyChanged(nameof(ThemeMenuHeader));
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var text = $"Crosspose GUI v{GetVersion()}\n\n" +
                   "Windows + WSL container orchestrator.\n\n" +
                   "Key features:\n" +
                   "- Unified ps for Docker (Windows) and Podman (WSL)\n" +
                   "- Container, image, and volume views\n" +
                   "- Launch Doctor and Dekompose tools\n\n" +
                   "CLI equivalents:\n" +
                   "  crosspose --help\n" +
                   "  crosspose --version\n";
        var about = new AboutWindow(text) { Owner = this };
        about.ShowDialog();
    }

    public Visibility PortableModeMenuVisibility =>
        AppDataLocator.IsPortableMode ? Visibility.Collapsed : Visibility.Visible;

    private void OnOpenConfigDirectoryClick(object sender, RoutedEventArgs e)
    {
        var path = AppDataLocator.AppDataPath;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private void OnEnablePortableModeClick(object sender, RoutedEventArgs e)
    {
        var window = new PortableModeWindow { Owner = this };
        window.ShowDialog();
    }

    public string OfflineModeMenuHeader =>
        DoctorSettings.IsOfflineMode ? "Disable _Offline Mode" : "Enable _Offline Mode";

    private void OnToggleOfflineModeClick(object sender, RoutedEventArgs e)
    {
        var enabling = !DoctorSettings.IsOfflineMode;
        DoctorSettings.SetOfflineMode(enabling);
        OnPropertyChanged(nameof(OfflineModeMenuHeader));
        StartDoctorMonitor();
    }



    private void LaunchOrNotify(string friendlyName, string processName, bool useShell = true, IEnumerable<string>? args = null)
    {
        LaunchAndTrack(friendlyName, processName, useShell, args);
    }

    private Process? LaunchAndTrack(string friendlyName, string processName, bool useShell = true, IEnumerable<string>? args = null)
    {
        _logger.LogInformation("Attempting to launch {FriendlyName} via {Process}", friendlyName, processName);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = processName,
                UseShellExecute = useShell
            };
            if (args != null)
            {
                psi.Arguments = string.Join(" ", args.Select(a =>
                    a.Contains(' ') ? $"\"{a}\"" : a));
            }

            if (File.Exists(processName))
            {
                var exeDir = Path.GetDirectoryName(processName)!;
                // For Docker Desktop under resources, prefer starting in the Docker root (parent of resources)
                if (exeDir.Contains(Path.Combine("Docker", "resources"), StringComparison.OrdinalIgnoreCase))
                {
                    var parent = Directory.GetParent(exeDir)?.Parent?.FullName ?? Directory.GetParent(exeDir)?.FullName;
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        exeDir = parent;
                    }
                }

                psi.WorkingDirectory = exeDir;
                psi.UseShellExecute = true;
            }

            return Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch {FriendlyName}", friendlyName);
            MessageBox.Show(
                this,
                $"{friendlyName} could not be launched. Ensure it is installed and on PATH.\n\n{ex.Message}",
                "Crosspose",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return null;
        }
    }

    private string? ResolveDoctorGuiPath()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "Crosspose.Doctor.Gui.exe");
        if (File.Exists(local)) return local;
        _logger.LogWarning("Crosspose.Doctor.Gui.exe not found in output folder; falling back to PATH.");
        return null;
    }

    /// <summary>
    /// Launches Doctor.Gui as Administrator with --auto-fix so it silently applies
    /// portproxy rules and firewall entries, then closes. Called after 'up' when the
    /// current process is not elevated.
    /// </summary>
    private void LaunchDoctorElevatedForAutoFix()
    {
        var path = ResolveDoctorGuiPath() ?? "Crosspose.Doctor.Gui.exe";
        _logger.LogInformation("Requesting elevated Doctor launch for portproxy auto-fix.");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "--auto-fix",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory
            };
            Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User cancelled UAC prompt — silently ignore; they can run Doctor manually
            _logger.LogInformation("UAC prompt cancelled by user — portproxy rules were not applied.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to launch elevated Doctor for auto-fix.");
        }
    }

    private string? ResolveDekomposeGuiPath()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "Crosspose.Dekompose.Gui.exe");
        if (File.Exists(local)) return local;
        _logger.LogWarning("Crosspose.Dekompose.Gui.exe not found in output folder; falling back to PATH.");
        return null;
    }

    private static int GetRefreshIntervalSeconds() => CrossposeEnvironment.GuiRefreshIntervalSeconds;

    private string? ResolveDockerDesktopPath()
    {
        var path = CrossposeEnvironment.Path;
        if (string.IsNullOrWhiteSpace(path)) return null;

        foreach (var segment in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = segment.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            var dockerExe = Path.Combine(trimmed, "docker.exe");
            if (!File.Exists(dockerExe)) continue;

            var current = new DirectoryInfo(Path.GetDirectoryName(dockerExe)!);
            while (current != null)
            {
                var candidate = Path.Combine(current.FullName, "Docker Desktop.exe");
                if (File.Exists(candidate))
                {
                    // If found under resources, try parent Docker root first
                    if (candidate.Contains(Path.Combine("Docker", "resources"), StringComparison.OrdinalIgnoreCase))
                    {
                        var rootCandidate = Directory.GetParent(current.FullName)?.FullName;
                        if (!string.IsNullOrWhiteSpace(rootCandidate))
                        {
                            var top = Path.Combine(rootCandidate, "Docker Desktop.exe");
                            if (File.Exists(top))
                            {
                                _logger.LogInformation("Found Docker Desktop at {Path}", top);
                                return top;
                            }
                        }
                    }

                    _logger.LogInformation("Found Docker Desktop at {Path}", candidate);
                    return candidate;
                }
                current = current.Parent;
            }
        }

        _logger.LogWarning("Docker Desktop not found via PATH search; falling back to process name.");
        return null;
    }

    private void OnContainerDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ContainersList.SelectedItem is ContainerRow row)
        {
            var details = new ContainerDetailsWindow(row, _loggerFactory, _logStore, _combinedRunner, _composeOrchestrator) { Owner = this };
            details.Show();
            e.Handled = true;
        }
    }

    private static string GetVersion() =>
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";
}

    public enum ContainerExitState
    {
        Unknown,
        Running,
        ExitedSuccess,
        ExitedFailure,
        ExitedUnknown
    }

public class ContainerRow : INotifyPropertyChanged
{
        public string UniqueId { get; set; } = string.Empty;
        public string Platform { get; set; } = string.Empty;
        public string HostPlatform { get; set; } = string.Empty;
        public string Id { get; set; } = string.Empty;
        private string _image = string.Empty;
        public string Image
        {
            get => _image;
            set
            {
                if (_image != value)
                {
                    _image = value;
                    OnPropertyChanged(nameof(Image));
                    OnPropertyChanged(nameof(ImageShort));
                }
            }
        }
        public string ImageShort => Crosspose.Core.Orchestration.ImageNames.Short(_image);
        public string Ports { get; set; } = string.Empty;
        private string _state = string.Empty;
        public string State
        {
            get => _state;
            set
            {
                if (_state != value)
                {
                    _state = value;
                    OnPropertyChanged(nameof(State));
                    OnPropertyChanged(nameof(EffectiveState));
                    UpdateDisplayState();
                }
            }
        }
        public string Status { get; set; } = string.Empty;
        private string? _health;
        public string? Health
        {
            get => _health;
            set
            {
                if (_health != value)
                {
                    _health = value;
                    OnPropertyChanged(nameof(Health));
                    OnPropertyChanged(nameof(EffectiveState));
                    UpdateDisplayState();
                }
            }
        }
        /// <summary>
        /// State value used for the status indicator. Returns "unhealthy" when the container is
        /// running but its healthcheck reports failure, so the converter can show amber instead of green.
        /// </summary>
        public string EffectiveState =>
            string.Equals(_state, "running", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_health, "unhealthy", StringComparison.OrdinalIgnoreCase)
                ? "unhealthy"
                : _state;
        private ContainerExitState _exitState = ContainerExitState.Unknown;
        public ContainerExitState ExitState
        {
            get => _exitState;
            set
            {
                if (_exitState != value)
                {
                    _exitState = value;
                    OnPropertyChanged(nameof(ExitState));
                    UpdateDisplayState();
                }
            }
        }
        public string Project { get; set; } = string.Empty;
        public string ProjectDisplay => string.IsNullOrWhiteSpace(Project) ? "(unassigned)" : Project;
        private string _displayState = "Unknown";
        public string DisplayState
        {
            get => _displayState;
            private set
            {
                if (_displayState != value)
                {
                    _displayState = value;
                    OnPropertyChanged(nameof(DisplayState));
                }
            }
        }

        private void UpdateDisplayState()
        {
            if (ExitState == ContainerExitState.ExitedFailure)
            {
                DisplayState = "errored";
                return;
            }

            if (ExitState == ContainerExitState.ExitedSuccess)
            {
                DisplayState = "exited";
                return;
            }

            if (string.Equals(_state, "running", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_health) &&
                !string.Equals(_health, "healthy", StringComparison.OrdinalIgnoreCase))
            {
                DisplayState = _health; // "unhealthy" or "starting"
                return;
            }

            DisplayState = string.IsNullOrWhiteSpace(State) ? "Unknown" : State;
        }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (_isRunning != value)
            {
                _isRunning = value;
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(ActionLabel));
                OnPropertyChanged(nameof(State));
            }
        }
    }

    public string ActionLabel => IsRunning ? "Stop" : "Start";

    private bool _isPulling;
    public bool IsPulling
    {
        get => _isPulling;
        set { if (_isPulling != value) { _isPulling = value; OnPropertyChanged(nameof(IsPulling)); } }
    }

    private double _pullProgress = -1;
    public double PullProgress
    {
        get => _pullProgress;
        set
        {
            if (Math.Abs(_pullProgress - value) > 0.01)
            {
                _pullProgress = value;
                OnPropertyChanged(nameof(PullProgress));
                OnPropertyChanged(nameof(IsPullIndeterminate));
                OnPropertyChanged(nameof(PullProgressText));
            }
        }
    }

    public bool IsPullIndeterminate => _pullProgress < 0;
    public string PullProgressText => _pullProgress < 0 ? "Pulling..." : $"{_pullProgress:F0}%";

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

    internal sealed record GroupedEntries(string Key, List<ContainerRow> Rows);

public class ProjectGroupRow
{
    public string Name { get; set; } = string.Empty;
    public bool IsExpanded { get; set; } = true;
    public ObservableCollection<ContainerRow> Containers { get; } = new();
}

public class ImageRow : INotifyPropertyChanged
{
    public string HostPlatform { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public string State { get; set; } = "available";
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class VolumeRow : INotifyPropertyChanged
{
    public string HostPlatform { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public string State { get; set; } = "available";
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class ProjectEntry
{
    /// <summary>Set for a bundle folder opened with --bundle or File &gt; Open Bundle Folder.</summary>
    public Crosspose.Core.Bundles.BundleManifest? Bundle { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Created { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public DateTime LastWriteTime { get; set; }
    public int FileCount { get; set; }
}


public class DeploymentRow : INotifyPropertyChanged
{
    public string Project { get; set; } = string.Empty;
    /// <summary>compose, or kubernetes for a dekompose --runtime kubernetes bundle.</summary>
    public string Runtime { get; set; } = "compose";
    public string Version { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;

    private string _platformStatus = "Unknown";
    public string PlatformStatus
    {
        get => _platformStatus;
        set
        {
            if (_platformStatus != value)
            {
                _platformStatus = value;
                OnPropertyChanged(nameof(PlatformStatus));
            }
        }
    }

    private string _lastAction = "None";
    public string LastAction
    {
        get => _lastAction;
        set
        {
            if (_lastAction != value)
            {
                _lastAction = value;
                OnPropertyChanged(nameof(LastAction));
            }
        }
    }

    private string _lastUpdated = string.Empty;
    public string LastUpdated
    {
        get => _lastUpdated;
        set
        {
            if (_lastUpdated != value)
            {
                _lastUpdated = value;
                OnPropertyChanged(nameof(LastUpdated));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ChartFileRow
{
    public string FileName { get; set; } = string.Empty;
    public string ChartName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string SizeDisplay { get; set; } = string.Empty;
    public string Modified { get; set; } = string.Empty;
    public string? ValuesFilePath { get; set; }
    public string? DekomposeConfigPath { get; set; }
    public string AssociatedFilesLabel
    {
        get
        {
            var parts = new List<string>(2);
            if (ValuesFilePath is not null) parts.Add("values");
            if (DekomposeConfigPath is not null) parts.Add("dekompose");
            return string.Join(", ", parts);
        }
    }
}
