using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Crosspose.Core.Dev;

public sealed record DevWatchEvent(string Service, string Message, bool IsError = false);

/// <summary>
/// Watches the host folders of services in dev mode and reloads a service once its folder has been quiet for the
/// profile's debounce. Runs on Windows: inotify does not see changes under /mnt/c, so the Linux side cannot watch.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DevWatcher : IDisposable
{
    private readonly DevController _controller;
    private readonly ILogger _logger;
    private readonly Dictionary<string, ServiceWatch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public DevWatcher(DevController controller, ILogger logger)
    {
        _controller = controller;
        _logger = logger;
    }

    public event Action<DevWatchEvent>? Activity;

    public IReadOnlyCollection<string> WatchedServices
    {
        get { lock (_gate) return _watches.Keys.ToList(); }
    }

    public bool IsWatching(string service)
    {
        lock (_gate) return _watches.ContainsKey(service);
    }

    public bool Start(string service)
    {
        var entry = _controller.LoadManifest().Find(service);
        var state = _controller.LoadState();
        if (entry is null || !state.Services.TryGetValue(service, out var svc) || !svc.Enabled)
        {
            Report(service, "not in dev mode; nothing to watch", true, "not_in_dev_mode");
            return false;
        }

        var folders = entry.Variables
            .Select(v => svc.Paths.GetValueOrDefault(v))
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (folders.Count == 0)
        {
            Report(service, "no existing folder to watch", true, "folder_missing");
            return false;
        }

        lock (_gate)
        {
            if (_watches.ContainsKey(service)) return true;
            var watch = new ServiceWatch(this, entry, folders);
            _watches[service] = watch;
        }
        Report(service, $"watching {string.Join(", ", folders)} (debounce {entry.EffectiveDebounceMs} ms, action {entry.EffectiveAction})");
        return true;
    }

    public void Stop(string service)
    {
        ServiceWatch? watch;
        lock (_gate)
        {
            if (!_watches.Remove(service, out watch)) return;
        }
        watch.Dispose();
        Report(service, "stopped watching");
    }

    public void Dispose()
    {
        List<ServiceWatch> all;
        lock (_gate)
        {
            all = _watches.Values.ToList();
            _watches.Clear();
        }
        foreach (var watch in all) watch.Dispose();
    }

    private void Report(string service, string message, bool isError = false, string? reason = null)
    {
        if (isError)
            _logger.LogWarning("event=dev.watch.failed service={Service} reason={Reason} message={Message}", service, reason ?? "error", message);
        else
            _logger.LogInformation("event=dev.watch service={Service} message={Message}", service, message);
        Activity?.Invoke(new DevWatchEvent(service, message, isError));
    }

    internal static Regex GlobToRegex(string glob)
    {
        var pattern = Regex.Escape(glob.Replace('\\', '/'))
            .Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]");
        return new Regex("^" + pattern + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>A pattern without a slash matches the file name, one with a slash the path relative to the watched folder.</summary>
    internal static bool Matches(string relativePath, IReadOnlyList<Regex> include, IReadOnlyList<(Regex Regex, bool ByName)> ignore, IReadOnlyList<bool> includeByName)
    {
        var path = relativePath.Replace('\\', '/');
        var name = Path.GetFileName(path);
        if (ignore.Any(i => i.Regex.IsMatch(i.ByName ? name : path))) return false;
        if (include.Count == 0) return true;
        for (var i = 0; i < include.Count; i++)
        {
            if (include[i].IsMatch(includeByName[i] ? name : path)) return true;
        }
        return false;
    }

    private sealed class ServiceWatch : IDisposable
    {
        private readonly DevWatcher _owner;
        private readonly DevServiceEntry _entry;
        private readonly List<FileSystemWatcher> _watchers = new();
        private readonly List<Regex> _include;
        private readonly List<bool> _includeByName;
        private readonly List<(Regex, bool)> _ignore;
        private readonly Timer _timer;
        private readonly SemaphoreSlim _reloadLock = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private readonly object _sync = new();
        private DateTime _firstPending = DateTime.MinValue;
        private int _pendingChanges;
        private string? _lastPath;

        public ServiceWatch(DevWatcher owner, DevServiceEntry entry, IEnumerable<string> folders)
        {
            _owner = owner;
            _entry = entry;
            var includes = entry.Watch?.Include ?? new List<string>();
            _include = includes.Select(GlobToRegex).ToList();
            _includeByName = includes.Select(g => !g.Contains('/') && !g.Contains('\\')).ToList();
            _ignore = (entry.Watch?.Ignore ?? new List<string>())
                .Select(g => (GlobToRegex(g), !g.Contains('/') && !g.Contains('\\')))
                .ToList();
            _timer = new Timer(_ => OnQuiet(), null, Timeout.Infinite, Timeout.Infinite);

            foreach (var folder in folders)
            {
                var watcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024
                };
                watcher.Changed += (_, e) => OnChange(folder, e.FullPath);
                watcher.Created += (_, e) => OnChange(folder, e.FullPath);
                watcher.Deleted += (_, e) => OnChange(folder, e.FullPath);
                watcher.Renamed += (_, e) => OnChange(folder, e.FullPath);
                watcher.Error += (_, e) =>
                {
                    // Buffer overflow loses events but a reload still needs to happen.
                    _owner.Report(_entry.Service, $"watcher error, reloading anyway: {e.GetException().Message}", true, "watcher_error");
                    OnChange(folder, folder);
                };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
        }

        private void OnChange(string folder, string fullPath)
        {
            var relative = Path.GetRelativePath(folder, fullPath);
            if (relative != "." && !Matches(relative, _include, _ignore, _includeByName)) return;

            lock (_sync)
            {
                if (_pendingChanges == 0) _firstPending = DateTime.UtcNow;
                _pendingChanges++;
                _lastPath = relative;
                var debounce = _entry.EffectiveDebounceMs;
                // A build that never goes quiet still reloads after ten debounce windows.
                var waited = (DateTime.UtcNow - _firstPending).TotalMilliseconds;
                var due = waited >= debounce * 10 ? 0 : debounce;
                _timer.Change(due, Timeout.Infinite);
            }
        }

        private async void OnQuiet()
        {
            int changes;
            string? last;
            lock (_sync)
            {
                changes = _pendingChanges;
                last = _lastPath;
                _pendingChanges = 0;
            }
            if (changes == 0 || _cts.IsCancellationRequested) return;

            if (!await _reloadLock.WaitAsync(0).ConfigureAwait(false))
            {
                // A reload is running: keep the changes pending and try again after it.
                lock (_sync)
                {
                    if (_pendingChanges == 0) _firstPending = DateTime.UtcNow;
                    _pendingChanges += changes;
                    _timer.Change(_entry.EffectiveDebounceMs, Timeout.Infinite);
                }
                return;
            }

            try
            {
                _owner.Report(_entry.Service, $"{changes} change(s), last {last}; reloading ({_entry.EffectiveAction})");
                var result = await _owner._controller.ReloadAsync(_entry.Service, _cts.Token).ConfigureAwait(false);
                _owner.Report(_entry.Service, result.Message, !result.Success, result.Success ? null : "reload_failed");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _owner.Report(_entry.Service, $"reload failed: {ex.Message}", true, "reload_exception");
            }
            finally
            {
                _reloadLock.Release();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            _timer.Dispose();
        }
    }
}
