using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class CodeRetrievalService : ICodeRetrievalService
{
    private readonly ITrigramIndexService _index;
    private readonly IRepositoryService _repo;
    private readonly ISettingsService _settings;
    private readonly ILogger<CodeRetrievalService> _logger;

    private static readonly Regex IdentifierRegex =
        new(@"[A-Za-z_][A-Za-z0-9_]{2,}", RegexOptions.Compiled);

    public CodeRetrievalService(ITrigramIndexService index, IRepositoryService repo,
        ISettingsService settings, ILogger<CodeRetrievalService> logger)
    {
        _index = index;
        _repo = repo;
        _settings = settings;
        _logger = logger;
    }

    public RetrievalResult BuildContext(string userPrompt, string? activeDocumentPath)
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

        // 3. Trigram search on candidate identifiers / phrases.
        var terms = ExtractTerms(userPrompt);
        foreach (var term in terms)
        {
            if (budget <= 0) break;
            var hits = _index.Search(term, 5);
            foreach (var hit in hits)
            {
                if (budget <= 0) break;
                if (included.Contains(hit.FilePath)) continue;
                AppendSnippet(sb, hit.FilePath, hit.Line, included, order, ref budget);
            }
        }

        var context = sb.Length == 0 ? string.Empty : "Relevant repository context:\n" + sb;
        return new RetrievalResult(context, order);
    }

    private IEnumerable<string> ExtractTerms(string prompt)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the","and","for","with","this","that","from","have","what","how","where",
            "please","code","file","function","method","class","add","fix","change","make"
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
