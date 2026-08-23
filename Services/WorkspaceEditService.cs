using System.Text;
using System.Text.RegularExpressions;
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
            if (existed)
            {
                var existing = await File.ReadAllTextAsync(abs);
                if (existing.Length >= 80 && content.Length < existing.Length * 0.5)
                    return new EditResult(false,
                        $"Refused: the new content ({content.Length} chars) is far smaller than the current file " +
                        $"({existing.Length} chars). write_file must contain the COMPLETE updated file, not a fragment. " +
                        "To change only part of a file, use apply_edit instead.");
            }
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
        if (string.IsNullOrEmpty(oldString))
            return new EditResult(false, "oldString is empty; provide the exact text to replace.");
        try
        {
            var content = await File.ReadAllTextAsync(abs);

            // 1. Exact match (must be unique).
            int first = content.IndexOf(oldString, StringComparison.Ordinal);
            if (first >= 0)
            {
                int second = content.IndexOf(oldString, first + oldString.Length, StringComparison.Ordinal);
                if (second >= 0)
                    return new EditResult(false, "oldString is not unique; add more surrounding context.");
                return await CommitEditAsync(abs, repoRelativePath, content, first, oldString.Length, newString);
            }

            // 2. Whitespace-tolerant match (models frequently get indentation slightly wrong).
            var (start, length, count) = FuzzyLocate(content, oldString);
            if (count == 1)
                return await CommitEditAsync(abs, repoRelativePath, content, start, length, newString);
            if (count > 1)
                return new EditResult(false, "oldString matches multiple places; add more surrounding context.");

            // 3. Retry after stripping "N: " line-number prefixes the model may have copied from read output.
            var deNumbered = Regex.Replace(oldString, @"(?m)^[ \t]*\d+:[ \t]?", "");
            if (deNumbered.Length > 0 && deNumbered != oldString)
            {
                int f3 = content.IndexOf(deNumbered, StringComparison.Ordinal);
                if (f3 >= 0 && content.IndexOf(deNumbered, f3 + deNumbered.Length, StringComparison.Ordinal) < 0)
                    return await CommitEditAsync(abs, repoRelativePath, content, f3, deNumbered.Length, newString);
                var (s3, l3, c3) = FuzzyLocate(content, deNumbered);
                if (c3 == 1)
                    return await CommitEditAsync(abs, repoRelativePath, content, s3, l3, newString);
            }

            return new EditResult(false,
                "oldString not found. Read the file again and copy the exact text, or use write_file with the full content.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ApplyEdit failed {Path}", abs);
            return new EditResult(false, $"Edit failed: {ex.Message}");
        }
    }

    private async Task<EditResult> CommitEditAsync(string abs, string rel, string content,
        int start, int length, string newString)
    {
        var updated = content.Remove(start, length).Insert(start, newString);
        await WriteAtomicAsync(abs, updated);
        await _index.UpdateFileAsync(abs);
        FileChanged?.Invoke(abs);
        return new EditResult(true, $"Applied edit to {rel}.", abs);
    }

    /// <summary>
    /// Locates <paramref name="oldString"/> in <paramref name="content"/> ignoring differences in
    /// runs of whitespace. Returns the start index and length in the ORIGINAL content, plus the
    /// number of matches (so the caller can require uniqueness).
    /// </summary>
    private static (int Start, int Length, int Count) FuzzyLocate(string content, string oldString)
    {
        string needle = Regex.Replace(oldString, @"\s+", " ").Trim();
        if (needle.Length == 0) return (-1, 0, 0);

        var sb = new StringBuilder(content.Length);
        var map = new List<int>(content.Length); // normalized char index -> original index
        bool prevSpace = false;
        for (int i = 0; i < content.Length; i++)
        {
            if (char.IsWhiteSpace(content[i]))
            {
                if (sb.Length == 0) continue;                 // trim leading whitespace
                if (!prevSpace) { sb.Append(' '); map.Add(i); prevSpace = true; }
            }
            else
            {
                sb.Append(content[i]); map.Add(i); prevSpace = false;
            }
        }
        int normLen = sb.Length;
        while (normLen > 0 && sb[normLen - 1] == ' ') normLen--; // trim trailing
        string norm = sb.ToString(0, normLen);

        int count = 0, start = -1, length = 0, from = 0;
        while (true)
        {
            int idx = norm.IndexOf(needle, from, StringComparison.Ordinal);
            if (idx < 0) break;
            count++;
            if (count == 1)
            {
                int origStart = map[idx];
                int origEnd = map[idx + needle.Length - 1];
                start = origStart;
                length = origEnd - origStart + 1;
            }
            else break; // a second match is enough to know it is ambiguous
            from = idx + 1;
        }
        return count >= 1 ? (start, length, count) : (-1, 0, 0);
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
