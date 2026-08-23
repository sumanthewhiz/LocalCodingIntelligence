namespace LocalCodingIntelligence.Models;

/// <summary>
/// Persisted global application settings (settings.json).
/// </summary>
public class AppSettings
{
    public string? LastRepoPath { get; set; }
    public string SelectedModelAlias { get; set; } = "qwen2.5-coder-7b";
    public double SplitterRatio { get; set; } = 3.0; // left : right = 3 : 1
    public int RightPaneIndex { get; set; }
    public List<string> OpenTabPaths { get; set; } = new();
    public string? ActiveTabPath { get; set; }
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WordWrap { get; set; }
    public List<string> IgnoreGlobs { get; set; } = new();
    public bool ApproveEdits { get; set; }
}

/// <summary>
/// Defaults read from appsettings.json (not user-mutated at runtime).
/// </summary>
public class AppDefaults
{
    public string DefaultModelAlias { get; set; } = "qwen2.5-coder-7b";
    public string PreferredDevice { get; set; } = "CPU"; // "CPU" (most reliable) or "NPU"
    public string BuildCommand { get; set; } = ""; // optional; empty = auto-detect dotnet build
    public List<string> AlternateModelAliases { get; set; } = new();
    public long MaxFileBytes { get; set; } = 1_048_576;
    public int MaxIndexResults { get; set; } = 50;
    public int RagBudgetBytes { get; set; } = 10_240;
    public int MaxAgentIterations { get; set; } = 8;
    public int ContextWindowTokens { get; set; } = 8192;
    public double CompactionThresholdRatio { get; set; } = 0.65;
    public List<string> IgnoreGlobs { get; set; } = new();
}
