using System.Text;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Embedding-based semantic index. Files are split into overlapping line-windows ("chunks");
/// each chunk is embedded once (locally, on CPU/NPU) and stored as an L2-normalized vector.
/// A query is embedded and compared by cosine similarity (== dot product for unit vectors).
/// Persisted per repo and updated incrementally as code changes.
/// </summary>
public class SemanticIndexService : ISemanticIndexService
{
    private readonly IFoundryLocalService _foundry;
    private readonly IRepositoryService _repo;
    private readonly ISettingsService _settings;
    private readonly ILogger<SemanticIndexService> _logger;
    private readonly object _lock = new();

    private sealed class Chunk
    {
        public string Path = string.Empty;   // absolute
        public int StartLine;                 // 1-based
        public int EndLine;
        public string Preview = string.Empty; // representative line for the snippet
        public float[] Vector = Array.Empty<float>();
    }

    /// <summary>Per-file fingerprint used for fast incremental reconciliation.</summary>
    private struct FileMeta
    {
        public long MtimeTicks;
        public long Size;
        public string Hash;
    }

    private readonly List<Chunk> _chunks = new();
    private readonly Dictionary<string, FileMeta> _fileMeta = new(StringComparer.OrdinalIgnoreCase);
    private int _dim;

    public bool IsAvailable => _foundry.EmbeddingReady;
    public int ChunkCount { get { lock (_lock) return _chunks.Count; } }
    public int IndexedFileCount { get { lock (_lock) return _fileMeta.Count; } }
    public bool HasPersistedIndex { get { lock (_lock) return _fileMeta.Count > 0 || _chunks.Count > 0; } }

    public SemanticIndexService(IFoundryLocalService foundry, IRepositoryService repo,
        ISettingsService settings, ILogger<SemanticIndexService> logger)
    {
        _foundry = foundry;
        _repo = repo;
        _settings = settings;
        _logger = logger;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _chunks.Clear();
            _fileMeta.Clear();
            _dim = 0;
        }
    }

    /// <summary>
    /// Incrementally reconciles the on-disk repo with the persisted index: embeds new and
    /// timestamp-changed files, drops deleted files, and leaves unchanged files untouched.
    /// A first run (empty index) embeds everything; later runs only touch the delta. Saves
    /// periodically so an interrupted run resumes instead of restarting.
    /// </summary>
    public async Task ReconcileAsync(string repoId, string repoRoot, IProgress<double>? progress,
        CancellationToken ct)
    {
        if (!IsAvailable)
        {
            _logger.LogInformation("Semantic reconcile skipped: no embedding model.");
            return;
        }

        // Snapshot current files + fingerprints (stat only; no reads for unchanged files).
        var current = _repo.EnumerateFiles().ToList();
        var currentStat = new Dictionary<string, (long mtime, long size)>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in current)
        {
            try { var fi = new FileInfo(f); if (fi.Exists) currentStat[f] = (fi.LastWriteTimeUtc.Ticks, fi.Length); }
            catch { }
        }

        // Deletions: indexed files no longer on disk.
        List<string> toRemove;
        List<string> toIndex;
        lock (_lock)
        {
            toRemove = _fileMeta.Keys.Where(p => !currentStat.ContainsKey(p)).ToList();
            toIndex = currentStat
                .Where(kv => !_fileMeta.TryGetValue(kv.Key, out var m)
                             || m.MtimeTicks != kv.Value.mtime || m.Size != kv.Value.size)
                .Select(kv => kv.Key)
                .ToList();
        }

        foreach (var p in toRemove)
            lock (_lock) RemoveInternal(p);

        _logger.LogInformation(
            "Semantic reconcile: {New} file(s) to (re)index, {Del} removed, {Total} on disk, {Indexed} already indexed.",
            toIndex.Count, toRemove.Count, currentStat.Count, IndexedFileCount);

        int maxChunks = _settings.Defaults.SemanticMaxChunks;
        int total = Math.Max(1, toIndex.Count);
        int done = 0;
        bool dirty = toRemove.Count > 0;

        foreach (var file in toIndex)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await IndexFileAsync(file, ct)) dirty = true;
            }
            catch (OperationCanceledException) { await SaveAsync(repoId); throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Semantic index failed for {File}", file); }

            done++;
            progress?.Report((double)done / total * 100.0);
            if (done % 25 == 0 && dirty) { await SaveAsync(repoId); dirty = false; } // resumable checkpoint
            if (ChunkCount >= maxChunks)
            {
                _logger.LogInformation("Semantic index reached the {Max}-chunk cap; stopping.", maxChunks);
                break;
            }
        }

        if (dirty || toRemove.Count > 0) await SaveAsync(repoId);
        progress?.Report(100.0);
    }

    public async Task UpdateFileAsync(string path, CancellationToken ct = default)
    {
        if (!IsAvailable) return;
        if (_repo.IsIgnored(path)) return;
        try { await IndexFileAsync(path, ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning(ex, "Semantic update failed {Path}", path); }
    }

    public Task RemoveFileAsync(string path)
    {
        lock (_lock) RemoveInternal(path);
        return Task.CompletedTask;
    }

    private void RemoveInternal(string path)
    {
        _chunks.RemoveAll(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
        _fileMeta.Remove(path);
    }

    /// <summary>Embeds/re-embeds a single file. Returns true if the index changed.</summary>
    private async Task<bool> IndexFileAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0 || info.Length > _settings.Defaults.MaxFileBytes) return false;

        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path, ct); } catch { return false; }

        var meta = new FileMeta
        {
            MtimeTicks = info.LastWriteTimeUtc.Ticks,
            Size = info.Length,
            Hash = LooksBinary(bytes) ? "binary"
                : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16]
        };

        if (meta.Hash == "binary")
        {
            // Record so we don't keep re-reading it, but store no chunks.
            lock (_lock) { RemoveInternal(path); _fileMeta[path] = meta; }
            return true;
        }

        lock (_lock)
        {
            // Same content (hash) already indexed -> just refresh the timestamp, skip embedding.
            if (_fileMeta.TryGetValue(path, out var existing) && existing.Hash == meta.Hash)
            {
                _fileMeta[path] = meta;
                return existing.MtimeTicks != meta.MtimeTicks || existing.Size != meta.Size;
            }
        }

        string content = Encoding.UTF8.GetString(bytes);
        var rel = _repo.ToRepoRelative(path);
        var windows = ChunkLines(content).ToList();

        // Embed the chunk texts (path prefix helps the model anchor the snippet).
        var texts = windows.Select(w => $"// {rel}\n{w.Text}").ToList();
        var vectors = new List<float[]>();
        int batch = Math.Max(1, _settings.Defaults.SemanticEmbedBatch);
        for (int i = 0; i < texts.Count; i += batch)
        {
            ct.ThrowIfCancellationRequested();
            var slice = texts.GetRange(i, Math.Min(batch, texts.Count - i));
            var vs = await _foundry.EmbedAsync(slice, ct);
            vectors.AddRange(vs);
        }

        lock (_lock)
        {
            // Replace any existing chunks for this file.
            _chunks.RemoveAll(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
            for (int i = 0; i < windows.Count && i < vectors.Count; i++)
            {
                var vec = vectors[i];
                if (vec.Length == 0) continue;
                if (_dim == 0) _dim = vec.Length;
                _chunks.Add(new Chunk
                {
                    Path = path,
                    StartLine = windows[i].StartLine,
                    EndLine = windows[i].EndLine,
                    Preview = windows[i].Preview,
                    Vector = vec
                });
            }
            _fileMeta[path] = meta;
        }
        return true;
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int k, CancellationToken ct)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(query)) return Array.Empty<SearchHit>();

        Chunk[] snapshot;
        lock (_lock)
        {
            if (_chunks.Count == 0) return Array.Empty<SearchHit>();
            snapshot = _chunks.ToArray();
        }

        // Qwen3-Embedding retrieves better when the query carries a short instruction.
        var instruction = _settings.Defaults.SemanticQueryInstruction;
        var queryText = string.IsNullOrWhiteSpace(instruction)
            ? query
            : $"Instruct: {instruction}\nQuery: {query}";

        var qv = (await _foundry.EmbedAsync(new[] { queryText }, ct)).FirstOrDefault();
        if (qv is null || qv.Length == 0) return Array.Empty<SearchHit>();

        var scored = new List<SearchHit>(snapshot.Length);
        foreach (var c in snapshot)
        {
            if (c.Vector.Length != qv.Length) continue;
            double dot = 0;
            for (int i = 0; i < qv.Length; i++) dot += (double)qv[i] * c.Vector[i];
            scored.Add(new SearchHit
            {
                FilePath = c.Path,
                Line = c.StartLine,
                Snippet = c.Preview,
                Score = dot
            });
        }

        return scored.OrderByDescending(h => h.Score).Take(k).ToList();
    }

    // ---- chunking ----

    private readonly record struct Window(int StartLine, int EndLine, string Text, string Preview);

    private IEnumerable<Window> ChunkLines(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        int size = Math.Max(8, _settings.Defaults.SemanticChunkLines);
        int overlap = Math.Clamp(_settings.Defaults.SemanticChunkOverlap, 0, size - 1);
        int step = Math.Max(1, size - overlap);

        // Per-file chunk cap: for very large files, grow the window so the whole file is still
        // covered but with at most ~MaxChunksPerFile embeddings (keeps big files from stalling
        // the build on the slow on-device embedding model).
        int maxPerFile = Math.Max(1, _settings.Defaults.SemanticMaxChunksPerFile);
        int estChunks = (lines.Length + step - 1) / step;
        if (estChunks > maxPerFile)
        {
            step = Math.Max(step, (lines.Length + maxPerFile - 1) / maxPerFile);
            size = step + overlap;
        }

        for (int start = 0; start < lines.Length; start += step)
        {
            int end = Math.Min(lines.Length, start + size);
            var sb = new StringBuilder();
            string preview = string.Empty;
            for (int i = start; i < end; i++)
            {
                sb.AppendLine(lines[i]);
                if (preview.Length == 0 && IsInformativeLine(lines[i]))
                    preview = lines[i].Trim();
            }
            // Fallback: first non-empty line if nothing "informative" was found.
            if (preview.Length == 0)
                for (int i = start; i < end; i++)
                    if (lines[i].Trim().Length > 0) { preview = lines[i].Trim(); break; }
            var text = sb.ToString();
            if (text.Trim().Length == 0) { if (end >= lines.Length) break; else continue; }
            yield return new Window(start + 1, end,
                text.Length > 6000 ? text[..6000] : text,
                preview.Length > 160 ? preview[..160] : preview);
            if (end >= lines.Length) break;
        }
    }

    /// <summary>A line worth showing as a snippet: skips imports, namespaces, lone braces, comments.</summary>
    private static bool IsInformativeLine(string line)
    {
        var t = line.Trim();
        if (t.Length < 4) return false;
        if (t is "{" or "}" or "};") return false;
        if (t.StartsWith("namespace ", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.StartsWith("using ", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.StartsWith("import ", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.StartsWith("package ", StringComparison.OrdinalIgnoreCase)) return false;
        if (t.StartsWith("//") || t.StartsWith("*") || t.StartsWith("/*") || t.StartsWith("#")) return false;
        return t.Any(char.IsLetter);
    }

    private static bool LooksBinary(byte[] bytes)
    {
        int limit = Math.Min(bytes.Length, 8000);
        for (int i = 0; i < limit; i++)
            if (bytes[i] == 0) return true;
        return false;
    }

    // ---- persistence (compact binary, atomic write) ----

    public Task SaveAsync(string repoId)
    {
        Chunk[] snapshot;
        KeyValuePair<string, FileMeta>[] meta;
        int dim;
        lock (_lock)
        {
            snapshot = _chunks.ToArray();
            meta = _fileMeta.ToArray();
            dim = _dim;
        }

        var path = Path.Combine(_settings.RepoDataDir(repoId), "semantic.bin");
        var tmp = path + ".tmp";
        try
        {
            using (var fs = File.Create(tmp))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8))
            {
                bw.Write(new[] { (byte)'L', (byte)'C', (byte)'S', (byte)2 }); // format v2
                bw.Write(dim);
                bw.Write(snapshot.Length);
                foreach (var c in snapshot)
                {
                    bw.Write(c.Path);
                    bw.Write(c.StartLine);
                    bw.Write(c.EndLine);
                    bw.Write(c.Preview);
                    bw.Write(c.Vector.Length);
                    foreach (var f in c.Vector) bw.Write(f);
                }
                bw.Write(meta.Length);
                foreach (var kv in meta)
                {
                    bw.Write(kv.Key);
                    bw.Write(kv.Value.MtimeTicks);
                    bw.Write(kv.Value.Size);
                    bw.Write(kv.Value.Hash);
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save semantic index for {RepoId}", repoId);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task LoadAsync(string repoId)
    {
        var path = Path.Combine(_settings.RepoDataDir(repoId), "semantic.bin");
        if (!File.Exists(path)) { Clear(); return Task.CompletedTask; }
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs, Encoding.UTF8);
            var magic = br.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != 'L' || magic[1] != 'C' || magic[2] != 'S')
            { Clear(); return Task.CompletedTask; }
            int version = magic[3];

            int dim = br.ReadInt32();
            int count = br.ReadInt32();
            var chunks = new List<Chunk>(count);
            for (int i = 0; i < count; i++)
            {
                var c = new Chunk
                {
                    Path = br.ReadString(),
                    StartLine = br.ReadInt32(),
                    EndLine = br.ReadInt32(),
                    Preview = br.ReadString()
                };
                int vlen = br.ReadInt32();
                var v = new float[vlen];
                for (int j = 0; j < vlen; j++) v[j] = br.ReadSingle();
                c.Vector = v;
                chunks.Add(c);
            }
            int mcount = br.ReadInt32();
            var metas = new Dictionary<string, FileMeta>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < mcount; i++)
            {
                var key = br.ReadString();
                var fm = new FileMeta
                {
                    MtimeTicks = br.ReadInt64(),
                    Size = br.ReadInt64(),
                    Hash = br.ReadString()
                };
                metas[key] = fm;
            }

            lock (_lock)
            {
                Clear();
                _dim = dim;
                _chunks.AddRange(chunks);
                foreach (var kv in metas) _fileMeta[kv.Key] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load semantic index for {RepoId}; will rebuild.", repoId);
            Clear();
        }
        return Task.CompletedTask;
    }
}
