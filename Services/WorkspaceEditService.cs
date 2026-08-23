using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class WorkspaceEditService : IWorkspaceEditService
{
    private readonly IRepositoryService _repo;
    private readonly ITrigramIndexService _index;
    private readonly ILogger<WorkspaceEditService> _logger;

    public event Action<string>? FileChanged;

    public WorkspaceEditService(IRepositoryService repo, ITrigramIndexService index,
        ILogger<WorkspaceEditService> logger)
    {
        _repo = repo;
        _index = index;
        _logger = logger;
    }

    private EditResult? Validate(string repoRelativePath, out string abs)
    {
        abs = string.Empty;
        if (_repo.Current is null)
            return new EditResult(false, "No repository is open.");
        abs = _repo.ToAbsolute(repoRelativePath);
        if (!_repo.IsWithinRepo(abs))
            return new EditResult(false, $"Path is outside the repository: {repoRelativePath}");
        if (_repo.IsIgnored(abs))
            return new EditResult(false, $"Path is in an ignored location: {repoRelativePath}");
        return null;
    }

    private async Task WriteAtomicAsync(string abs, string content)
    {
        var dir = Path.GetDirectoryName(abs)!;
        Directory.CreateDirectory(dir);
        var tmp = abs + ".lci.tmp";
        await File.WriteAllTextAsync(tmp, content);
        if (File.Exists(abs)) File.Delete(abs);
        File.Move(tmp, abs);
    }

    public async Task<EditResult> WriteFileAsync(string repoRelativePath, string content)
    {
        var err = Validate(repoRelativePath, out var abs);
        if (err is not null) return err;
        try
        {
            bool existed = File.Exists(abs);
            await WriteAtomicAsync(abs, content);
            await _index.UpdateFileAsync(abs);
            FileChanged?.Invoke(abs);
            return new EditResult(true,
                $"{(existed ? "Updated" : "Created")} {repoRelativePath} ({content.Length} chars).", abs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WriteFile failed {Path}", abs);
            return new EditResult(false, $"Write failed: {ex.Message}");
        }
    }

    public async Task<EditResult> CreateFileAsync(string repoRelativePath, string content)
    {
        var err = Validate(repoRelativePath, out var abs);
        if (err is not null) return err;
        if (File.Exists(abs))
            return new EditResult(false, $"File already exists: {repoRelativePath}");
        return await WriteFileAsync(repoRelativePath, content);
    }

    public async Task<EditResult> ApplyEditAsync(string repoRelativePath, string oldString, string newString)
    {
        var err = Validate(repoRelativePath, out var abs);
        if (err is not null) return err;
        if (!File.Exists(abs))
            return new EditResult(false, $"File not found: {repoRelativePath}");
        try
        {
            var content = await File.ReadAllTextAsync(abs);
            int first = content.IndexOf(oldString, StringComparison.Ordinal);
            if (first < 0)
                return new EditResult(false, "oldString not found in file.");
            int second = content.IndexOf(oldString, first + oldString.Length, StringComparison.Ordinal);
            if (second >= 0)
                return new EditResult(false, "oldString is not unique; add more context.");

            var updated = content.Remove(first, oldString.Length).Insert(first, newString);
            await WriteAtomicAsync(abs, updated);
            await _index.UpdateFileAsync(abs);
            FileChanged?.Invoke(abs);
            return new EditResult(true, $"Applied edit to {repoRelativePath}.", abs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyEdit failed {Path}", abs);
            return new EditResult(false, $"Edit failed: {ex.Message}");
        }
    }

    public async Task<EditResult> DeleteFileAsync(string repoRelativePath)
    {
        var err = Validate(repoRelativePath, out var abs);
        if (err is not null) return err;
        if (!File.Exists(abs))
            return new EditResult(false, $"File not found: {repoRelativePath}");
        try
        {
            File.Delete(abs);
            await _index.RemoveFileAsync(abs);
            FileChanged?.Invoke(abs);
            return new EditResult(true, $"Deleted {repoRelativePath}.", abs);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DeleteFile failed {Path}", abs);
            return new EditResult(false, $"Delete failed: {ex.Message}");
        }
    }
}
