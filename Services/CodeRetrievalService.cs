using System.Text;
using System.Text.RegularExpressions;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class CodeRetrievalService : ICodeRetrievalService
{
    private readonly ITrigramIndexService _index;
    private readonly ISemanticIndexService _semantic;
    private readonly IRepositoryService _repo;
    private readonly ISettingsService _settings;
    private readonly ILogger<CodeRetrievalService> _logger;

    private static readonly Regex IdentifierRegex =
        new(@"[A-Za-z_][A-Za-z0-9_]{2,}", RegexOptions.Compiled);

    public CodeRetrievalService(ITrigramIndexService index, ISemanticIndexService semantic,
        IRepositoryService repo, ISettingsService settings, ILogger<CodeRetrievalService> logger)
    {
        _index = index;
        _semantic = semantic;
        _repo = repo;
        _settings = settings;
        _logger = logger;
    }

    public async Task<RetrievalResult> BuildContextAsync(string userPrompt, string? activeDocumentPath,
        CancellationToken ct)
    {
        if (_repo.Current is null) return new RetrievalResult(string.Empty, Array.Empty<string>());

        int budget = _settings.Defaults.RagBudgetBytes;
        var sb = new StringBuilder();
        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        // 1. Active document first (highest priority).
        if (!string.IsNullOrEmpty(activeDocumentPath) && File.Exists(activeDocumentPath))
            AppendFileExcerpt(sb, activeDocumentPath, included, order, ref budget, maxBytes: budget / 2);

        // 2. Explicit @-mentions.
        foreach (Match m in Regex.Matches(userPrompt, @"@([^\s]+)"))
        {
            var mentioned = _repo.ToAbsolute(m.Groups[1].Value);
            if (File.Exists(mentioned))
                AppendFileExcerpt(sb, mentioned, included, order, ref budget, maxBytes: 4096);
        }

        // 3. Overview/"what is this project" queries: keyword/semantic search can still miss the
        //    high-level intent, so seed the README and the main entry-point source directly.
        if (IsOverviewQuery(userPrompt))
        {
            foreach (var path in OverviewSeedFiles())
            {
                if (budget <= 0) break;
                AppendFileExcerpt(sb, path, included, order, ref budget, maxBytes: Math.Min(budget, 6000));
            }
        }

        // 4. Hybrid retrieval: fuse lexical (trigram) + semantic (embeddings) via RRF.
        //    Skip low-signal config/dotfiles (e.g. .gitignore) that pollute overview answers.
        var fused = await FusedHitsAsync(userPrompt, ct);
        foreach (var hit in fused)
        {
            if (budget <= 0) break;
            if (included.Contains(hit.FilePath)) continue;
            if (IsLowSignalFile(hit.FilePath)) continue;
            AppendSnippet(sb, hit.FilePath, hit.Line, included, order, ref budget);
        }

        var context = sb.Length == 0 ? string.Empty : "Relevant repository context:\n" + sb;
        return new RetrievalResult(context, order);
    }

    private static readonly string[] OverviewCues =
    {
        "explain", "describe", "overview", "summary", "summarize", "summarise", "purpose",
        "what is this", "what does this", "what's this", "whats this", "what this",
        "about this", "tell me about", "high level", "high-level", "how does this work",
        "what does it do", "what do you do"
    };

    private static bool IsOverviewQuery(string prompt)
    {
        var p = prompt.ToLowerInvariant();
        if (OverviewCues.Any(c => p.Contains(c))) return true;
        var words = p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 4 &&
               (p.Contains("project") || p.Contains("repo") || p.Contains("codebase") || p.Contains("app"));
    }

    /// <summary>README(s) first, then the most likely entry-point source file(s).</summary>
    private IEnumerable<string> OverviewSeedFiles()
    {
        var files = _repo.EnumerateFiles().ToList();
        var seeds = new List<string>();

        seeds.AddRange(files
            .Where(f => Path.GetFileNameWithoutExtension(f).Equals("readme", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(f).StartsWith("readme", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(SafeLength));

        string[] entryNames = { "main", "program", "app", "index", "startup", "__main__" };
        var repoName = Path.GetFileName(_repo.Current!.RootPath.TrimEnd(Path.DirectorySeparatorChar));
        seeds.AddRange(files
            .Where(IsSourceFile)
            .Where(f =>
            {
                var stem = Path.GetFileNameWithoutExtension(f);
                return entryNames.Contains(stem, StringComparer.OrdinalIgnoreCase)
                       || stem.Equals(repoName, StringComparison.OrdinalIgnoreCase);
            })
            .OrderByDescending(SafeLength));

        if (seeds.Count == 0)
        {
            var biggest = files.Where(IsSourceFile).OrderByDescending(SafeLength).FirstOrDefault();
            if (biggest is not null) seeds.Add(biggest);
        }

        return seeds.Distinct(StringComparer.OrdinalIgnoreCase).Take(3);
    }

    private long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".ts", ".tsx", ".js", ".jsx",
        ".py", ".go", ".rs", ".java", ".kt", ".rb", ".php", ".swift", ".m", ".mm", ".vb"
    };

    private static bool IsSourceFile(string path) => SourceExtensions.Contains(Path.GetExtension(path));

    /// <summary>Config/metadata files that are almost never the answer to a code question.</summary>
    private static readonly HashSet<string> LowSignalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", ".gitattributes", ".gitmodules", ".editorconfig", ".gitkeep",
        ".dockerignore", ".npmignore", ".prettierignore", "license", "license.txt",
        "license.md", "copying", "notice", ".ds_store", "thumbs.db"
    };

    private static bool IsLowSignalFile(string path)
    {
        if (LowSignalNames.Contains(Path.GetFileName(path))) return true;
        return Path.GetExtension(path).Equals(".lock", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reciprocal Rank Fusion of trigram (per prompt identifier) and semantic (whole prompt)
    /// rankings, keyed by file. Returns fused hits best-first.
    /// </summary>
    private async Task<List<SearchHit>> FusedHitsAsync(string userPrompt, CancellationToken ct)
    {
        int rrfK = Math.Max(1, _settings.Defaults.RrfK);
        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var repr = new Dictionary<string, SearchHit>(StringComparer.OrdinalIgnoreCase);

        void Fuse(IReadOnlyList<Models.SearchHit> ranked)
        {
            for (int rank = 0; rank < ranked.Count; rank++)
            {
                var h = ranked[rank];
                var key = h.FilePath;
                scores.TryGetValue(key, out var s);
                scores[key] = s + 1.0 / (rrfK + rank);
                if (!repr.ContainsKey(key)) repr[key] = h; // first (best) occurrence as representative
            }
        }

        // Lexical: run each salient identifier, keep best-ranked file order.
        var lexical = new List<Models.SearchHit>();
        var seenLex = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in ExtractTerms(userPrompt))
        {
            foreach (var h in _index.Search(term, 5))
                if (seenLex.Add(h.FilePath)) lexical.Add(h);
        }
        Fuse(lexical);

        // Semantic: embed the whole prompt, top-K chunks (deduped to best per file).
        if (_semantic.IsAvailable)
        {
            try
            {
                var sem = await _semantic.SearchAsync(userPrompt, _settings.Defaults.SemanticTopK, ct);
                var perFile = new List<Models.SearchHit>();
                var seenSem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in sem)
                    if (seenSem.Add(h.FilePath)) perFile.Add(h);
                Fuse(perFile);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Semantic retrieval failed; using lexical only."); }
        }

        return scores
            .OrderByDescending(kv => kv.Value)
            .Select(kv => repr[kv.Key])
            .ToList();
    }

    private IEnumerable<string> ExtractTerms(string prompt)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the","and","for","with","this","that","from","have","what","how","where","why","who",
            "please","code","file","files","function","method","class","add","fix","change","make",
            "explain","describe","summary","summarize","summarise","overview","about","project",
            "repo","repository","codebase","app","application","does","doing","tell","give","detailed",
            "detail","work","works","working","using","use","used","its","was","are","can","you"
        };
        return IdentifierRegex.Matches(prompt)
            .Select(m => m.Value)
            .Where(v => !stop.Contains(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8);
    }

    private void AppendFileExcerpt(StringBuilder sb, string path, HashSet<string> included,
        List<string> order, ref int budget, int maxBytes)
    {
        if (included.Contains(path)) return;
        try
        {
            var text = File.ReadAllText(path);
            if (text.Length > maxBytes) text = text[..maxBytes] + "\n... (truncated)";
            var rel = _repo.ToRepoRelative(path);
            var block = $"\n=== {rel} ===\n{text}\n";
            sb.Append(block);
            budget -= block.Length;
            included.Add(path);
            order.Add(rel);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "RAG read failed {Path}", path); }
    }

    private void AppendSnippet(StringBuilder sb, string path, int line, HashSet<string> included,
        List<string> order, ref int budget)
    {
        try
        {
            var lines = File.ReadAllLines(path);
            int start = Math.Max(0, line - 6);
            int end = Math.Min(lines.Length, line + 6);
            var rel = _repo.ToRepoRelative(path);
            var excerpt = new StringBuilder();
            excerpt.Append($"\n=== {rel} (lines {start + 1}-{end}) ===\n");
            for (int i = start; i < end; i++)
                excerpt.Append($"{i + 1}: {lines[i]}\n");
            var block = excerpt.ToString();
            sb.Append(block);
            budget -= block.Length;
            included.Add(path);
            order.Add($"{rel}:{line}");
        }
        catch (Exception ex) { _logger.LogWarning(ex, "RAG snippet failed {Path}", path); }
    }
}
