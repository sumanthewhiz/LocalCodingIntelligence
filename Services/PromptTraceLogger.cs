using System.Text;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Thread-safe, append-only implementation of <see cref="IPromptTraceLogger"/>. Everything stays
/// on the local machine - the file lives next to the app log under the LocalApplicationData folder.
/// </summary>
public sealed class PromptTraceLogger : IPromptTraceLogger
{
    private readonly ILogger<PromptTraceLogger> _logger;
    private readonly object _lock = new();
    private int _step;

    public string LogFilePath { get; }

    public PromptTraceLogger(ILogger<PromptTraceLogger> logger)
    {
        _logger = logger;
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalCodingIntelligence", "logs");
        Directory.CreateDirectory(dir);
        LogFilePath = Path.Combine(dir, "prompt-trace.log");
    }

    public void BeginTurn(string? repoName, string? model, string? device, string prompt)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("================================================================================");
        sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]  repo: {repoName ?? "(none)"}  |  model: {model ?? "(none)"} ({device ?? "?"})");
        sb.AppendLine("--------------------------------------------------------------------------------");
        sb.AppendLine($"PROMPT: {prompt}");
        Append(sb.ToString());
        lock (_lock) _step = 0;
    }

    public void Step(string kind, string text)
    {
        int n;
        lock (_lock) n = ++_step;
        var label = LabelFor(kind);
        // Indent continuation lines so multi-line step text (e.g. the retrieval query list) stays readable.
        var body = (text ?? string.Empty).Replace("\n", "\n        ");
        Append($"  {n,2}. {label,-9} {body}{Environment.NewLine}");
    }

    public void EndTurn(string outcome, string answer)
    {
        var sb = new StringBuilder();
        sb.AppendLine("--------------------------------------------------------------------------------");
        sb.AppendLine($"OUTCOME: {outcome}");
        if (!string.IsNullOrWhiteSpace(answer))
        {
            sb.AppendLine("ANSWER:");
            foreach (var line in answer.Replace("\r\n", "\n").Split('\n'))
                sb.AppendLine("    " + line);
        }
        sb.AppendLine("================================================================================");
        Append(sb.ToString());
    }

    private static string LabelFor(string kind) => kind switch
    {
        "prompt" => "PROMPT",
        "retrieval" => "RETRIEVE",
        "model-call" => "MODEL",
        "model-said" => "MODEL",
        "tool" => "TOOL",
        "observation" => "RESULT",
        "final" => "FINAL",
        "error" => "ERROR",
        _ => (kind ?? "STEP").ToUpperInvariant()
    };

    private void Append(string text)
    {
        try
        {
            lock (_lock) File.AppendAllText(LogFilePath, text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Prompt-trace append failed.");
        }
    }
}
