namespace LocalCodingIntelligence.Models;

/// <summary>Semantic indexing state for a project.</summary>
public enum SemanticStatus
{
    NotIndexed,
    Indexing,
    Indexed,
    Disabled
}

/// <summary>
/// Persistent record for a single project (repo) the user has opened. Tracks the semantic
/// indexing status and load/unload history so we can avoid full rebuilds on startup.
/// </summary>
public class ProjectRecord
{
    public string RepoId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public SemanticStatus SemanticStatus { get; set; } = SemanticStatus.NotIndexed;
    public string EmbeddingModel { get; set; } = string.Empty;
    public int ChunkCount { get; set; }
    public int IndexedFileCount { get; set; }
    public DateTime? FirstIndexedUtc { get; set; }
    public DateTime? LastIndexedUtc { get; set; }
    public DateTime? LastOpenedUtc { get; set; }
    public DateTime? LastClosedUtc { get; set; }
}

/// <summary>Root document persisted as projects.json.</summary>
public class ProjectRegistry
{
    public Dictionary<string, ProjectRecord> Projects { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}
