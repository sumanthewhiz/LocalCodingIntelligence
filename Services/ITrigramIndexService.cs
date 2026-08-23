using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

public interface ITrigramIndexService
{
    Task BuildAsync(string repoRoot, IProgress<double>? progress, CancellationToken ct);
    Task UpdateFileAsync(string path);
    Task RemoveFileAsync(string path);
    IReadOnlyList<SearchHit> Search(string query, int maxResults = 50);
    Task LoadAsync(string repoId);
    Task SaveAsync(string repoId);
    void Clear();
    int FileCount { get; }
}
