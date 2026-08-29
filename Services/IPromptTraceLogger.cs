namespace LocalCodingIntelligence.Services;

/// <summary>
/// Appends a single, combined, human-readable trace file that records the full step-by-step
/// execution of every prompt (retrieval queries, model calls, tool calls, observations and the
/// final answer). One file across all repos/sessions: <c>logs/prompt-trace.log</c>.
/// </summary>
public interface IPromptTraceLogger
{
    /// <summary>Write the header for a new prompt turn and start capturing its steps.</summary>
    void BeginTurn(string? repoName, string? model, string? device, string prompt);

    /// <summary>Append one workflow step (retrieval, model-call, tool, observation, ...).</summary>
    void Step(string kind, string text);

    /// <summary>Close the current turn with the final answer (or stopped/error state).</summary>
    void EndTurn(string outcome, string answer);

    /// <summary>Absolute path to the combined trace log file.</summary>
    string LogFilePath { get; }
}
