namespace LocalCodingIntelligence.Models;

/// <summary>
/// Per-repo chat session: full message list plus a rolling summary for compaction.
/// </summary>
public class ChatSession
{
    public List<ChatMessage> Messages { get; set; } = new();
    public string RollingSummary { get; set; } = string.Empty;

    public int TotalTokenEstimate => Messages.Sum(m => m.TokenEstimate)
        + ChatMessage.EstimateTokens(RollingSummary);
}
