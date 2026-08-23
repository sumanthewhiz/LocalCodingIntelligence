namespace LocalCodingIntelligence.Services;

/// <summary>Result of compiling the repository.</summary>
public record BuildResult(bool Success, string Summary);

public interface IBuildService
{
    /// <summary>True when a buildable target (or a configured build command) is available.</summary>
    bool CanBuild { get; }

    /// <summary>Compiles the current repository and returns a concise pass/fail summary.</summary>
    Task<BuildResult> BuildAsync(CancellationToken ct);
}
