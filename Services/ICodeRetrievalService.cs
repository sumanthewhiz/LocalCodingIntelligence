namespace LocalCodingIntelligence.Services;

/// <summary>
/// Result of a retrieval pass: the assembled context block, the repo-relative paths of the
/// excerpts included, and the human-readable retrieval queries/terms that were fired (for the
/// workflow trace and the prompt-trace log).
/// </summary>
public record RetrievalResult(
    string Context,
    IReadOnlyList<string> IncludedFiles,
    IReadOnlyList<string> Queries);

public interface ICodeRetrievalService
{
    /// <summary>
    /// Turns a user prompt (and optionally the active document path) into a budgeted context block
    /// of relevant code excerpts, fusing lexical (trigram) and semantic (embedding) retrieval via
    /// Reciprocal Rank Fusion. Returns the context plus the files/excerpts that were included.
    /// </summary>
    Task<RetrievalResult> BuildContextAsync(string userPrompt, string? activeDocumentPath,
        CancellationToken ct);
}
