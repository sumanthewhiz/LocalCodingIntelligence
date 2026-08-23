using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

public record AgentStep(string Kind, string Text);

public interface IChatOrchestrator
{
    /// <summary>
    /// Runs one agentic turn for the user's message. Streams incremental updates via callbacks:
    /// onToken for assistant text, onStep for status/tool observations.
    /// Returns the final answer text.
    /// </summary>
    Task<string> RunTurnAsync(
        string userMessage,
        string? activeDocumentPath,
        Action<string> onToken,
        Action<AgentStep> onStep,
        CancellationToken ct);
}
