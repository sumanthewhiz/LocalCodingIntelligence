using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Semantic (embedding-based) code index. Complements the lexical trigram index:
/// it finds code by meaning/concept, not exact substrings. Backed by a local
/// CPU/NPU embedding model via <see cref="IFoundryLocalService"/>.
/// </summary>
public interface ISemanticIndexService
{
    /// <summary>True when an embedding model is available and the index can be used.</summary>
    bool IsAvailable { get; }

    /// <summary>Number of embedded chunks currently held.</summary>
    int ChunkCount { get; }

    /// <summary>Number of files whose fingerprints are recorded in the index.</summary>
    int IndexedFileCount { get; }

    /// <summary>True when a persisted index (chunks and/or file fingerprints) has been loaded.</summary>
    bool HasPersistedIndex { get; }

    /// <summary>
    /// Incrementally reconciles the index with the current repo state: embeds new and changed
    /// files (by timestamp/size), removes deleted files, leaves unchanged files untouched.
    /// An empty index reconciles into a full first build. Saves periodically so it is resumable.
    /// </summary>
    Task ReconcileAsync(string repoId, string repoRoot, IProgress<double>? progress, CancellationToken ct);

    Task UpdateFileAsync(string path, CancellationToken ct = default);
    Task RemoveFileAsync(string path);

    /// <summary>Embeds the query and returns the most semantically similar code chunks.</summary>
    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int k, CancellationToken ct);

    Task LoadAsync(string repoId);
    Task SaveAsync(string repoId);
    void Clear();
}
