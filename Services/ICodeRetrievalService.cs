namespace LocalCodingIntelligence.Services;

/// <summary>
/// Result of a retrieval pass: the assembled context block and the repo-relative
/// paths of the excerpts that were included (used to visualize the workflow).
/// </summary>
public record RetrievalResult(string Context, IReadOnlyList<string> IncludedFiles);

public interface ICodeRetrievalService
{
    /// <summary>
    /// Turns a user prompt (and optionally the active document path) into a budgeted
    /// context block of relevant code excerpts from the repo, plus the files pulled in.
    /// </summary>
    RetrievalResult BuildContext(string userPrompt, string? activeDocumentPath);
}
