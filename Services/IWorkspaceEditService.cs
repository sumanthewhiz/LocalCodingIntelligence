namespace LocalCodingIntelligence.Services;

public record EditResult(bool Success, string Message, string? Path = null);

public interface IWorkspaceEditService
{
    Task<EditResult> WriteFileAsync(string repoRelativePath, string content);
    Task<EditResult> CreateFileAsync(string repoRelativePath, string content);
    Task<EditResult> ApplyEditAsync(string repoRelativePath, string oldString, string newString);
    Task<EditResult> DeleteFileAsync(string repoRelativePath);

    /// <summary>Raised (with absolute path) after a successful write/create/delete.</summary>
    event Action<string>? FileChanged;
}
