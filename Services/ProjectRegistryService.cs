using System.Text.Json;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class ProjectRegistryService : IProjectRegistryService
{
    private readonly ISettingsService _settings;
    private readonly ILogger<ProjectRegistryService> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly object _lock = new();

    private ProjectRegistry _registry = new();
    private string RegistryPath => Path.Combine(_settings.AppDataRoot, "projects.json");

    public ProjectRegistryService(ISettingsService settings, ILogger<ProjectRegistryService> logger)
    {
        _settings = settings;
        _logger = logger;
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(RegistryPath))
            {
                var json = File.ReadAllText(RegistryPath);
                _registry = JsonSerializer.Deserialize<ProjectRegistry>(json) ?? new ProjectRegistry();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load projects.json; starting fresh.");
            _registry = new ProjectRegistry();
        }
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(_registry, JsonOptions);
            var tmp = RegistryPath + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(RegistryPath)) File.Delete(RegistryPath);
            File.Move(tmp, RegistryPath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save projects.json.");
        }
    }

    public ProjectRecord? Get(string repoId)
    {
        lock (_lock)
            return _registry.Projects.TryGetValue(repoId, out var r) ? Clone(r) : null;
    }

    public ProjectRecord OpenProject(string repoId, string path)
    {
        lock (_lock)
        {
            if (!_registry.Projects.TryGetValue(repoId, out var r))
            {
                r = new ProjectRecord { RepoId = repoId, Path = path };
                _registry.Projects[repoId] = r;
            }
            r.Path = path;
            r.LastOpenedUtc = DateTime.UtcNow;
            Save();
            return Clone(r);
        }
    }

    public void Update(ProjectRecord record)
    {
        lock (_lock)
        {
            _registry.Projects[record.RepoId] = Clone(record);
            Save();
        }
    }

    public void CloseProject(string repoId)
    {
        lock (_lock)
        {
            if (_registry.Projects.TryGetValue(repoId, out var r))
            {
                r.LastClosedUtc = DateTime.UtcNow;
                Save();
            }
        }
    }

    private static ProjectRecord Clone(ProjectRecord r) => new()
    {
        RepoId = r.RepoId,
        Path = r.Path,
        SemanticStatus = r.SemanticStatus,
        EmbeddingModel = r.EmbeddingModel,
        ChunkCount = r.ChunkCount,
        IndexedFileCount = r.IndexedFileCount,
        FirstIndexedUtc = r.FirstIndexedUtc,
        LastIndexedUtc = r.LastIndexedUtc,
        LastOpenedUtc = r.LastOpenedUtc,
        LastClosedUtc = r.LastClosedUtc
    };
}
