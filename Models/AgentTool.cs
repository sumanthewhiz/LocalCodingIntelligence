using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalCodingIntelligence.Models;

/// <summary>
/// Declarative schema for an agent tool (used to describe capabilities to the model).
/// </summary>
public class AgentTool
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Parameters { get; set; } = string.Empty; // human-readable param hint
}

/// <summary>
/// A parsed tool/action call emitted by the model via the JSON protocol.
/// </summary>
public class ToolCall
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("oldString")]
    public string? OldString { get; set; }

    [JsonPropertyName("newString")]
    public string? NewString { get; set; }

    [JsonPropertyName("startLine")]
    public int? StartLine { get; set; }

    [JsonPropertyName("endLine")]
    public int? EndLine { get; set; }

    [JsonPropertyName("answer")]
    public string? Answer { get; set; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
}
