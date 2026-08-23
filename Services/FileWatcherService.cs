using System.Collections.Concurrent;
using System.IO;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class FileWatcherService : IFileWatcherService, IDisposable
{
    private readonly ILogger<FileWatcherService> _logger;
    private FileSystemWatcher? _watcher;
    private readonly ConcurrentDictionary<string, DateTime> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _suppress = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FileChangeEvent> _events = new(StringComparer.OrdinalIgnoreCase);
    private System.Timers.Timer? _debounce;
    private const int DebounceMs = 350;

    public event Action<FileChangeEvent>? Changed;

    public FileWatcherService(ILogger<FileWatcherService> logger)
    {
        _logger = logger;
    }

    public void SuppressOnce(string fullPath)
    {
        _suppress[Path.GetFullPath(fullPath)] = DateTime.UtcNow;
    }

    public void Start(string repoRoot)
    {
        Stop();
        try
        {
            _watcher = new FileSystemWatcher(repoRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            _watcher.Created += (_, e) => Queue(new FileChangeEvent(FileChangeKind.Created, e.FullPath));
            _watcher.Changed += (_, e) => Queue(new FileChangeEvent(FileChangeKind.Changed, e.FullPath));
            _watcher.Deleted += (_, e) => Queue(new FileChangeEvent(FileChangeKind.Deleted, e.FullPath));
            _watcher.Renamed += (_, e) => Queue(new FileChangeEvent(FileChangeKind.Renamed, e.FullPath, e.OldFullPath));
            _watcher.EnableRaisingEvents = true;

            _debounce = new System.Timers.Timer(DebounceMs) { AutoReset = true };
            _debounce.Elapsed += (_, _) => Flush();
            _debounce.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start file watcher for {Root}", repoRoot);
        }
    }

    private void Queue(FileChangeEvent e)
    {
        _events[e.FullPath] = e;
        _pending[e.FullPath] = DateTime.UtcNow;
    }

    private void Flush()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _pending.ToArray())
        {
            if ((now - kv.Value).TotalMilliseconds < DebounceMs) continue;
            if (!_pending.TryRemove(kv.Key, out _)) continue;
            if (!_events.TryRemove(kv.Key, out var evt)) continue;

            if (_suppress.TryRemove(kv.Key, out var when)
                && (now - when).TotalMilliseconds < 4000)
            {
                continue; // app-driven change already handled
            }

            try { Changed?.Invoke(evt); }
            catch (Exception ex) { _logger.LogWarning(ex, "Change handler error for {Path}", kv.Key); }
        }
    }

    public void Stop()
    {
        _debounce?.Stop();
        _debounce?.Dispose();
        _debounce = null;
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
        _pending.Clear();
        _events.Clear();
    }

    public void Dispose() => Stop();
}
