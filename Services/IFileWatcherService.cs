namespace LocalCodingIntelligence.Services;

public enum FileChangeKind { Created, Changed, Deleted, Renamed }

public record FileChangeEvent(FileChangeKind Kind, string FullPath, string? OldFullPath = null);

public interface IFileWatcherService
{
    void Start(string repoRoot);
    void Stop();
    /// <summary>Raised (debounced, on a background thread) for repo file changes.</summary>
    event Action<FileChangeEvent>? Changed;

    /// <summary>Suppress events for a specific path briefly (used to coalesce app-driven writes).</summary>
    void SuppressOnce(string fullPath);
}
