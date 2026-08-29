using System.Text;
using System.Text.RegularExpressions;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class CodeRetrievalService : ICodeRetrievalService
{
    private readonly ITrigramIndexService _index;
    private readonly ISemanticIndexService _semantic;
    private readonly ICodeGraphService _graph;
    private readonly IRepositoryService _repo;
    private readonly ISettingsService _settings;
    private readonly ILogger<CodeRetrievalService> _logger;

    private static readonly Regex IdentifierRegex =
        new(@"[A-Za-z_][A-Za-z0-9_]{2,}", RegexOptions.Compiled);

    public CodeRetrievalService(ITrigramIndexService index, ISemanticIndexService semantic,
        ICodeGraphService graph, IRepositoryService repo, ISettingsService settings,
        ILogger<CodeRetrievalService> logger)
    {
        _index = index;
        _semantic = semantic;
        _graph = graph;
        _repo = repo;
        _settings = settings;
        _logger = logger;
    }

    public async Task<RetrievalResult> BuildContextAsync(string userPrompt, string? activeDocumentPath,
        CancellationToken ct)
    {
        var queries = new List<string>();
        if (_repo.Current is null)
            return new RetrievalResult(string.Empty, Array.Empty<string>(), queries);

        int budget = _settings.Defaults.RagBudgetBytes;
        var sb = new StringBuilder();
        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        // 1. Active document first (highest priority).
        if (!string.IsNullOrEmpty(activeDocumentPath) && File.Exists(activeDocumentPath))
        {
            AppendFileExcerpt(sb, activeDocumentPath, included, order, ref budget, maxBytes: budget / 2);
            queries.Add($"active document: {_repo.ToRepoRelative(activeDocumentPath)}");
        }

        // 2. Explicit @-mentions.
        var mentions = Regex.Matches(userPrompt, @"@([^\s]+)").Select(m => m.Groups[1].Value).ToList();
        foreach (var mtext in mentions)
        {
            var mentioned = _repo.ToAbsolute(mtext);
            if (File.Exists(mentioned))
                AppendFileExcerpt(sb, mentioned, included, order, ref budget, maxBytes: 4096);
        }
        if (mentions.Count > 0) queries.Add("@-mentions: " + string.Join(", ", mentions));

        // 3. Overview/"what is this project" queries: keyword/semantic search alone matches junk (a stray
        //    word in .gitignore), so seed the README and the main entry-point source directly.
        if (IsOverviewQuery(userPrompt))
        {
            var seeds = OverviewSeedFiles().ToList();
            foreach (var path in seeds)
            {
                if (budget <= 0) break;
                AppendFileExcerpt(sb, path, included, order, ref budget, maxBytes: Math.Min(budget, 6000));
            }
            if (seeds.Count > 0)
                queries.Add("overview seed (README + entry-point): " +
                    string.Join(", ", seeds.Select(p => _repo.ToRepoRelative(p))));
        }

        // Concept terms extracted from the prompt - fired at BOTH the code graph and the trigram index.
        var termList = ExtractTerms(userPrompt).ToList();

        // 3.5 Code graph: seed the DEFINITIONS whose names match the prompt's concept tokens, so
        //     the model sees the actual methods/classes (e.g. SystemProcessClassifier + Classify)
        //     up front - even if it later issues a poor search query. This is the symbol-aware
        //     bridge from natural language to code vocabulary.
        if (_graph.HasGraph && budget > 0 && termList.Count > 0)
        {
            queries.Add("code-graph symbol tokens [OR/union across tokens; each symbol ranked by "
                + "how many tokens overlap its name]: " + string.Join(", ", termList));
            // Search per concept-token and round-robin merge, so EVERY concept in the prompt is
            // represented (e.g. "user" -> IsUserProcess, "system" -> SystemProcessClassifier) instead
            // of one common token like "activity" flooding the results.
            var perTerm = termList.Select(t => _graph.SearchSymbols(t,
                SymbolKindGroup.Callables | SymbolKindGroup.Types, 4)).ToList();
            var symHits = new List<SymbolHit>();
            var seenSym = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int rank = 0; rank < 4 && symHits.Count < 8; rank++)
                foreach (var list in perTerm)
                {
                    if (rank >= list.Count) continue;
                    var s = list[rank].Symbol;
                    if (seenSym.Add($"{s.Qualified}@{s.FilePath}:{s.StartLine}")) symHits.Add(list[rank]);
                    if (symHits.Count >= 8) break;
                }

            if (symHits.Count > 0)
            {
                var head = new StringBuilder("\n=== Relevant symbols (tree-sitter code graph) ===\n");
                var seededContainers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in symHits)
                {
                    var s = h.Symbol;
                    int callers = _graph.ReferencingFiles(s.Name).Count;
                    head.AppendLine($"- [{s.Kind}] {s.Qualified}  {_repo.ToRepoRelative(s.FilePath)}:{s.StartLine}"
                        + (callers > 0 ? $"  (called from {callers} file(s))" : ""));
                    // For a matched type, also list its member methods so their names surface.
                    if (CodeSymbol.GroupOf(s.Kind) == SymbolKindGroup.Types && seededContainers.Add(s.Name))
                        foreach (var m in _graph.MembersOf(s.Name).Where(m =>
                                     CodeSymbol.GroupOf(m.Kind) == SymbolKindGroup.Callables).Take(12))
                            head.AppendLine($"    . {m.Kind} {m.Name}  {_repo.ToRepoRelative(m.FilePath)}:{m.StartLine}");
                }
                var block = head.ToString();
                sb.Append(block);
                budget -= block.Length;
                foreach (var h in symHits) order.Add($"{_repo.ToRepoRelative(h.Symbol.FilePath)}:{h.Symbol.StartLine}");
                queries.Add("code-graph matched symbols: " +
                    string.Join(", ", symHits.Take(8).Select(h => h.Symbol.Qualified)));

                // Seed the source of the top few matched definitions (bodies / class headers).
                foreach (var h in symHits.Take(4))
                {
                    if (budget <= 0) break;
                    AppendSymbolExcerpt(sb, h.Symbol, included, order, ref budget);
                }
            }
        }

        // 4. Hybrid retrieval: fuse lexical (trigram) + semantic (embeddings) via RRF.
        //    Skip low-signal config/dotfiles (e.g. .gitignore) that pollute overview answers.
        if (termList.Count > 0)
            queries.Add("hybrid index terms [trigram substring (AND of trigrams) + semantic embeddings, "
                + "fused via Reciprocal Rank Fusion]: " + string.Join(", ", termList));
        var fused = await FusedHitsAsync(userPrompt, ct);
        foreach (var hit in fused)
        {
            if (budget <= 0) break;
            if (included.Contains(hit.FilePath)) continue;
            if (IsLowSignalFile(hit.FilePath)) continue;
            AppendSnippet(sb, hit.FilePath, hit.Line, included, order, ref budget);
        }

        var context = sb.Length == 0 ? string.Empty : "Relevant repository context:\n" + sb;
        return new RetrievalResult(context, order, queries);
    }

    /// <summary>Seed the source of a symbol definition (method body / class header) into the context.</summary>
    private void AppendSymbolExcerpt(StringBuilder sb, CodeSymbol s, HashSet<string> included,
        List<string> order, ref int budget)
    {
        var key = $"{s.FilePath}#{s.StartLine}";
        if (!included.Add(key)) return;
        try
        {
            if (!File.Exists(s.FilePath)) return;
            var lines = File.ReadAllLines(s.FilePath);
            int start = Math.Max(1, s.StartLine);
            int end = Math.Min(lines.Length, Math.Min(s.EndLine, start + 40)); // cap long bodies
            var rel = _repo.ToRepoRelative(s.FilePath);
            var excerpt = new StringBuilder();
            excerpt.Append($"\n=== {s.Qualified} [{s.Kind}] {rel}:{start}-{end} ===\n");
            for (int i = start; i <= end; i++)
                excerpt.Append($"{i}: {lines[i - 1]}\n");
            var block = excerpt.ToString();
            sb.Append(block);
            budget -= block.Length;
            order.Add($"{rel}:{start}");
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Symbol excerpt failed for {Sym}", s.Qualified); }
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
        // Very short, non-specific prompts like "explain this project" / "what is this".
        var words = p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length <= 4 &&
               (p.Contains("project") || p.Contains("repo") || p.Contains("codebase") || p.Contains("app"));
    }

    /// <summary>README(s) first, then the most likely entry-point source file(s).</summary>
    private IEnumerable<string> OverviewSeedFiles()
    {
        var files = _repo.EnumerateFiles().ToList();
        var seeds = new List<string>();

        // READMEs (any casing/extension), largest first (usually the most complete).
        seeds.AddRange(files
            .Where(f => Path.GetFileNameWithoutExtension(f).Equals("readme", StringComparison.OrdinalIgnoreCase)
                        || Path.GetFileName(f).StartsWith("readme", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(SafeLength));

        // Entry-point / main source files by conventional name.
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

        // Fallback: the largest single source file (often the core of a small project).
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
        var name = Path.GetFileName(path);
        if (LowSignalNames.Contains(name)) return true;
        var ext = Path.GetExtension(path);
        return ext.Equals(".lock", StringComparison.OrdinalIgnoreCase);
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
