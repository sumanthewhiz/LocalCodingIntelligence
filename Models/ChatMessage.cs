using System.Text.Json.Serialization;

namespace LocalCodingIntelligence.Models;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool
}

/// <summary>
/// A single chat message with a rough token estimate.
/// </summary>
public class ChatMessage
{
    public ChatRole Role { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public int TokenEstimate { get; set; }

    /// <summary>Transient status/step messages (e.g. "Searching...") are not persisted verbatim.</summary>
    [JsonIgnore]
    public bool IsTransient { get; set; }

    public static int EstimateTokens(string text) => Math.Max(1, text.Length / 4);
}
