using System.Text;
using System.Text.Json;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Persistent trigram inverted index (Russ Cox / Google Code Search style).
/// </summary>
public class TrigramIndexService : ITrigramIndexService
{
    private readonly ISettingsService _settings;
    private readonly IRepositoryService _repo;
    private readonly ILogger<TrigramIndexService> _logger;
    private readonly object _lock = new();

    // trigram -> set of fileIds
    private readonly Dictionary<string, HashSet<int>> _postings = new();
    // fileId -> path
    private readonly Dictionary<int, string> _idToPath = new();
    private readonly Dictionary<string, int> _pathToId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _contentHash = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = 1;

    public int FileCount { get { lock (_lock) return _idToPath.Count; } }

    public TrigramIndexService(ISettingsService settings, IRepositoryService repo,
        ILogger<TrigramIndexService> logger)
    {
        _settings = settings;
        _repo = repo;
        _logger = logger;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _postings.Clear();
            _idToPath.Clear();
            _pathToId.Clear();
            _contentHash.Clear();
            _nextId = 1;
        }
    }

    public async Task BuildAsync(string repoRoot, IProgress<double>? progress, CancellationToken ct)
    {
        Clear();
        var files = _repo.EnumerateFiles().ToList();
        int total = Math.Max(1, files.Count);
        int done = 0;

        await Task.Run(() =>
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    IndexFileInternal(file);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to index {File}", file);
                }
                done++;
                if (done % 25 == 0 || done == total)
                    progress?.Report((double)done / total * 100.0);
            }
        }, ct);

        progress?.Report(100.0);
    }

    private static IEnumerable<string> Trigrams(string text)
    {
        var seen = new HashSet<string>();
        var lower = text.ToLowerInvariant();
        for (int i = 0; i + 3 <= lower.Length; i++)
        {
            var tg = lower.Substring(i, 3);
            if (seen.Add(tg))
                yield return tg;
        }
    }

    private static bool LooksBinary(byte[] bytes)
    {
        int limit = Math.Min(bytes.Length, 8000);
        for (int i = 0; i < limit; i++)
            if (bytes[i] == 0) return true;
        return false;
    }

    private void IndexFileInternal(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return;
        if (info.Length > _settings.Defaults.MaxFileBytes) return;

        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch { return; }
        if (LooksBinary(bytes)) return;

        string content;
        try { content = Encoding.UTF8.GetString(bytes); }
        catch { return; }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];

        lock (_lock)
        {
            if (_contentHash.TryGetValue(path, out var existing) && existing == hash
                && _pathToId.ContainsKey(path))
                return; // unchanged

            RemoveInternalNoLock(path);

            int id = _nextId++;
            _idToPath[id] = path;
            _pathToId[path] = id;
            _contentHash[path] = hash;

            foreach (var tg in Trigrams(content))
            {
                if (!_postings.TryGetValue(tg, out var set))
                {
                    set = new HashSet<int>();
                    _postings[tg] = set;
                }
                set.Add(id);
            }
        }
    }

    private void RemoveInternalNoLock(string path)
    {
        if (!_pathToId.TryGetValue(path, out var id)) return;
        _pathToId.Remove(path);
        _idToPath.Remove(id);
        _contentHash.Remove(path);
        foreach (var set in _postings.Values)
            set.Remove(id);
    }

    public Task UpdateFileAsync(string path)
    {
        if (_repo.IsIgnored(path)) return Task.CompletedTask;
        return Task.Run(() =>
        {
            try { IndexFileInternal(path); }
            catch (Exception ex) { _logger.LogWarning(ex, "UpdateFile failed {Path}", path); }
        });
    }

    public Task RemoveFileAsync(string path)
    {
        return Task.Run(() =>
        {
            lock (_lock) RemoveInternalNoLock(path);
        });
    }

    public IReadOnlyList<SearchHit> Search(string query, int maxResults = 50)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<SearchHit>();

        List<int> candidates;
        lock (_lock)
        {
            var qTrigrams = Trigrams(query).ToList();
            if (qTrigrams.Count == 0)
            {
                // Query shorter than 3 chars: scan all files.
                candidates = _idToPath.Keys.ToList();
            }
            else
            {
                HashSet<int>? working = null;
                foreach (var tg in qTrigrams)
                {
                    if (!_postings.TryGetValue(tg, out var set))
                    {
                        working = new HashSet<int>();
                        break;
                    }
                    if (working is null)
                        working = new HashSet<int>(set);
                    else
                        working.IntersectWith(set);
                    if (working.Count == 0) break;
                }
                candidates = working?.ToList() ?? new List<int>();
            }
        }

        var results = new List<SearchHit>();
        foreach (var id in candidates)
        {
            string path;
            lock (_lock)
            {
                if (!_idToPath.TryGetValue(id, out path!)) continue;
            }
            try
            {
                var lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    int col = lines[i].IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (col >= 0)
                    {
                        results.Add(new SearchHit
                        {
                            FilePath = path,
                            Line = i + 1,
                            Snippet = lines[i].Trim(),
                            Score = 100 - Math.Min(90, col)
                        });
                        if (results.Count >= maxResults) return Rank(results, maxResults);
                    }
                }
            }
            catch { /* file removed/locked */ }
        }

        return Rank(results, maxResults);
    }

    private static IReadOnlyList<SearchHit> Rank(List<SearchHit> hits, int max) =>
        hits.OrderByDescending(h => h.Score).Take(max).ToList();

    // ---- Persistence ----

    private record IndexSnapshot(
        Dictionary<string, List<int>> Postings,
        Dictionary<int, string> IdToPath,
        Dictionary<string, string> ContentHash,
        int NextId);

    public async Task SaveAsync(string repoId)
    {
        IndexSnapshot snapshot;
        lock (_lock)
        {
            snapshot = new IndexSnapshot(
                _postings.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
                new Dictionary<int, string>(_idToPath),
                new Dictionary<string, string>(_contentHash),
                _nextId);
        }
        var path = Path.Combine(_settings.RepoDataDir(repoId), "index.json");
        var tmp = path + ".tmp";
        try
        {
            await using (var fs = File.Create(tmp))
                await JsonSerializer.SerializeAsync(fs, snapshot);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save index for {RepoId}", repoId);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public async Task LoadAsync(string repoId)
    {
        var path = Path.Combine(_settings.RepoDataDir(repoId), "index.json");
        if (!File.Exists(path)) { Clear(); return; }
        try
        {
            await using var fs = File.OpenRead(path);
            var snapshot = await JsonSerializer.DeserializeAsync<IndexSnapshot>(fs);
            if (snapshot is null) { Clear(); return; }
            lock (_lock)
            {
                Clear();
                foreach (var kv in snapshot.Postings)
                    _postings[kv.Key] = new HashSet<int>(kv.Value);
                foreach (var kv in snapshot.IdToPath)
                {
                    _idToPath[kv.Key] = kv.Value;
                    _pathToId[kv.Value] = kv.Key;
                }
                foreach (var kv in snapshot.ContentHash)
                    _contentHash[kv.Key] = kv.Value;
                _nextId = snapshot.NextId;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load index for {RepoId}; will rebuild.", repoId);
            Clear();
        }
    }
}
