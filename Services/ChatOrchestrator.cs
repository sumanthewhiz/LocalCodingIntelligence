using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class ChatOrchestrator : IChatOrchestrator
{
    private readonly IFoundryLocalService _foundry;
    private readonly ICodeRetrievalService _retrieval;
    private readonly IRepositoryService _repo;
    private readonly IWorkspaceEditService _edit;
    private readonly ITrigramIndexService _index;
    private readonly IChatStore _chatStore;
    private readonly ISettingsService _settings;
    private readonly ILogger<ChatOrchestrator> _logger;

    public ChatOrchestrator(
        IFoundryLocalService foundry,
        ICodeRetrievalService retrieval,
        IRepositoryService repo,
        IWorkspaceEditService edit,
        ITrigramIndexService index,
        IChatStore chatStore,
        ISettingsService settings,
        ILogger<ChatOrchestrator> logger)
    {
        _foundry = foundry;
        _retrieval = retrieval;
        _repo = repo;
        _edit = edit;
        _index = index;
        _chatStore = chatStore;
        _settings = settings;
        _logger = logger;
    }

    private const string SystemPrompt = """
You are a local coding agent operating on the user's repository, running fully on-device.
To act, reply with a SINGLE fenced ```json code block containing exactly one action object.
Never fabricate file contents - always read_file before editing.

Available actions (JSON "action" field):
- {"action":"search_code","query":"text"}            -> search the repo (trigram index)
- {"action":"list_dir","path":"relative/dir"}         -> list a directory
- {"action":"read_file","path":"relative/file","startLine":1,"endLine":80} -> read a file (line range optional)
- {"action":"write_file","path":"relative/file","content":"FULL new content"} -> overwrite/create
- {"action":"create_file","path":"relative/file","content":"..."}
- {"action":"apply_edit","path":"relative/file","oldString":"unique existing text","newString":"replacement"}
- {"action":"delete_file","path":"relative/file"}
- {"action":"final","answer":"your final answer to the user"}

Rules:
- All paths are repository-relative.
- Emit only ONE json block per reply, nothing else.
- When you have enough information, use the "final" action.
""";

    public async Task<string> RunTurnAsync(
        string userMessage,
        string? activeDocumentPath,
        Action<string> onToken,
        Action<AgentStep> onStep,
        CancellationToken ct)
    {
        if (!_foundry.IsReady || _foundry.ActiveModel is null)
        {
            const string msg = "No local model is loaded. Use the Model menu to load a model first.";
            onStep(new AgentStep("error", msg));
            return msg;
        }

        var session = _chatStore.Session;
        var modelName = _foundry.ActiveModel.Alias;
        var device = _foundry.DeviceLabel;

        onStep(new AgentStep("prompt",
            $"Received your prompt ({CountWords(userMessage)} words). Preparing local context."));

        // Retrieve relevant code from the on-device trigram index.
        var retrieval = _retrieval.BuildContext(userMessage, activeDocumentPath);
        onStep(retrieval.IncludedFiles.Count > 0
            ? new AgentStep("retrieval",
                $"Trigram index -> pulled {retrieval.IncludedFiles.Count} relevant excerpt(s): {JoinFiles(retrieval.IncludedFiles)}")
            : new AgentStep("retrieval",
                "Trigram index -> no direct matches; the agent will search on demand."));

        int maxIter = _settings.Defaults.MaxAgentIterations;
        string finalAnswer = string.Empty;
        var scratch = new List<ChatMessage>();

        for (int iter = 0; iter < maxIter; iter++)
        {
            ct.ThrowIfCancellationRequested();

            onStep(new AgentStep("model-call", iter == 0
                ? $"Sent prompt + retrieved context to {modelName} ({device}). Reasoning..."
                : $"Sent the tool result back to {modelName} ({device}) to continue (step {iter + 1})."));

            var prompt = BuildMessages(session, retrieval.Context, userMessage, scratch);
            var raw = new StringBuilder();

            await foreach (var token in _foundry.StreamChatAsync(prompt, ct))
            {
                raw.Append(token);
                onToken(token);
            }

            var response = raw.ToString();
            var call = ParseAction(response);

            if (call is null)
            {
                // Model returned plain prose: treat as final answer.
                onStep(new AgentStep("model-said", "Model replied directly (no tool needed)."));
                finalAnswer = response.Trim();
                onStep(new AgentStep("final", "Composed the final answer."));
                break;
            }

            if (call.Action.Equals("final", StringComparison.OrdinalIgnoreCase))
            {
                onStep(new AgentStep("model-said", "Model has enough information and chose to answer."));
                finalAnswer = call.Answer ?? response.Trim();
                onStep(new AgentStep("final", "Composed the final answer."));
                break;
            }

            onStep(new AgentStep("model-said", $"Model requested the '{call.Action}' tool."));
            onStep(new AgentStep("tool", DescribeAction(call)));
            var observation = await ExecuteToolAsync(call, ct);
            onStep(new AgentStep("observation", SummariseObservation(call.Action, observation)));

            scratch.Add(new ChatMessage
            {
                Role = ChatRole.Assistant,
                Content = response,
                IsTransient = true,
                TokenEstimate = ChatMessage.EstimateTokens(response)
            });
            scratch.Add(new ChatMessage
            {
                Role = ChatRole.Tool,
                Content = $"Observation ({call.Action}):\n{observation}",
                IsTransient = true,
                TokenEstimate = ChatMessage.EstimateTokens(observation)
            });

            if (iter == maxIter - 1)
            {
                onStep(new AgentStep("final", "Reached the step limit; summarizing findings."));
                finalAnswer = "I reached the maximum number of agent steps. " +
                    "Here is what I found so far:\n" + observation;
            }
        }

        return string.IsNullOrWhiteSpace(finalAnswer)
            ? "(no answer produced)"
            : finalAnswer;
    }

    private static int CountWords(string s) =>
        s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static string JoinFiles(IReadOnlyList<string> files)
    {
        var shown = files.Take(5).ToList();
        var more = files.Count - shown.Count;
        return string.Join(", ", shown) + (more > 0 ? $" (+{more} more)" : string.Empty);
    }

    private static string SummariseObservation(string action, string observation)
    {
        var trimmed = observation.Trim();
        return action.ToLowerInvariant() switch
        {
            "search_code" => "Index results:\n" + Truncate(trimmed, 300),
            "read_file" => $"Read {observation.Split('\n').Length} line(s) from file.",
            "list_dir" => "Directory listing:\n" + Truncate(trimmed, 200),
            _ => "Result: " + Truncate(trimmed, 200)
        };
    }

    private List<ChatMessage> BuildMessages(ChatSession session, string rag, string userMessage,
        List<ChatMessage> scratch)
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = ChatRole.System, Content = SystemPrompt }
        };

        if (!string.IsNullOrWhiteSpace(session.RollingSummary))
            messages.Add(new ChatMessage
            {
                Role = ChatRole.System,
                Content = "Conversation summary so far:\n" + session.RollingSummary
            });

        // Recent verbatim turns (last 8 persisted messages).
        foreach (var m in session.Messages.Where(m => !m.IsTransient).TakeLast(8))
            messages.Add(m);

        if (!string.IsNullOrWhiteSpace(rag))
            messages.Add(new ChatMessage { Role = ChatRole.System, Content = rag });

        messages.Add(new ChatMessage { Role = ChatRole.User, Content = userMessage });
        messages.AddRange(scratch);
        return messages;
    }

    private static readonly Regex JsonBlockRegex =
        new(@"```(?:json)?\s*(\{.*?\})\s*```", RegexOptions.Singleline | RegexOptions.Compiled);

    private ToolCall? ParseAction(string response)
    {
        string? json = null;
        var m = JsonBlockRegex.Match(response);
        if (m.Success)
        {
            json = m.Groups[1].Value;
        }
        else
        {
            // Try a bare JSON object containing "action".
            int start = response.IndexOf('{');
            int end = response.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                var candidate = response.Substring(start, end - start + 1);
                if (candidate.Contains("\"action\""))
                    json = candidate;
            }
        }

        if (json is null) return null;
        try
        {
            var call = JsonSerializer.Deserialize<ToolCall>(json, ToolCall.JsonOptions);
            return string.IsNullOrWhiteSpace(call?.Action) ? null : call;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse action JSON.");
            return null;
        }
    }

    private static string DescribeAction(ToolCall c) => c.Action.ToLowerInvariant() switch
    {
        "search_code" => $"Searching for \"{c.Query}\"...",
        "list_dir" => $"Listing {c.Path}...",
        "read_file" => $"Reading {c.Path}...",
        "write_file" => $"Writing {c.Path}...",
        "create_file" => $"Creating {c.Path}...",
        "apply_edit" => $"Editing {c.Path}...",
        "delete_file" => $"Deleting {c.Path}...",
        _ => $"Running {c.Action}..."
    };

    private async Task<string> ExecuteToolAsync(ToolCall call, CancellationToken ct)
    {
        try
        {
            switch (call.Action.ToLowerInvariant())
            {
                case "search_code":
                    return SearchCode(call.Query ?? string.Empty);
                case "list_dir":
                    return ListDir(call.Path ?? ".");
                case "read_file":
                    return ReadFile(call.Path ?? string.Empty, call.StartLine, call.EndLine);
                case "write_file":
                    return (await _edit.WriteFileAsync(call.Path ?? "", call.Content ?? "")).Message;
                case "create_file":
                    return (await _edit.CreateFileAsync(call.Path ?? "", call.Content ?? "")).Message;
                case "apply_edit":
                    return (await _edit.ApplyEditAsync(call.Path ?? "", call.OldString ?? "",
                        call.NewString ?? "")).Message;
                case "delete_file":
                    return (await _edit.DeleteFileAsync(call.Path ?? "")).Message;
                default:
                    return $"Unknown action: {call.Action}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tool execution failed: {Action}", call.Action);
            return $"Error executing {call.Action}: {ex.Message}";
        }
    }

    private string SearchCode(string query)
    {
        var hits = _index.Search(query, 15);
        if (hits.Count == 0) return "No matches found.";
        var sb = new StringBuilder();
        foreach (var h in hits)
            sb.AppendLine($"{_repo.ToRepoRelative(h.FilePath)}:{h.Line}: {Truncate(h.Snippet, 160)}");
        return sb.ToString();
    }

    private string ListDir(string path)
    {
        var abs = _repo.ToAbsolute(path);
        if (!_repo.IsWithinRepo(abs)) return "Path outside repository.";
        if (!Directory.Exists(abs)) return "Directory not found.";
        var children = _repo.GetChildren(abs);
        var sb = new StringBuilder();
        foreach (var c in children)
            sb.AppendLine((c.IsDirectory ? "[dir]  " : "[file] ") + c.Name);
        return sb.Length == 0 ? "(empty)" : sb.ToString();
    }

    private string ReadFile(string path, int? startLine, int? endLine)
    {
        var abs = _repo.ToAbsolute(path);
        if (!_repo.IsWithinRepo(abs)) return "Path outside repository.";
        if (!File.Exists(abs)) return "File not found.";
        try
        {
            var lines = File.ReadAllLines(abs);
            int start = Math.Max(1, startLine ?? 1);
            int end = Math.Min(lines.Length, endLine ?? lines.Length);
            if (end - start > 400) end = start + 400; // cap
            var sb = new StringBuilder();
            for (int i = start; i <= end; i++)
                sb.AppendLine($"{i}: {lines[i - 1]}");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error reading file: {ex.Message}";
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
