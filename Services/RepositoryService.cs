using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class RepositoryService : IRepositoryService
{
    private readonly ISettingsService _settings;
    private readonly ILogger<RepositoryService> _logger;
    private HashSet<string> _ignoreNames = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _skipExtensions = new(StringComparer.OrdinalIgnoreCase);

    public RepositoryState? Current { get; private set; }

    public RepositoryService(ISettingsService settings, ILogger<RepositoryService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public void Open(string rootPath)
    {
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException($"Repository path not found: {rootPath}");

        rootPath = Path.GetFullPath(rootPath);
        Current = new RepositoryState
        {
            RootPath = rootPath,
            RepoId = RepositoryState.ComputeRepoId(rootPath)
        };

        _ignoreNames = new HashSet<string>(
            _settings.Settings.IgnoreGlobs.Count > 0
                ? _settings.Settings.IgnoreGlobs
                : _settings.Defaults.IgnoreGlobs,
            StringComparer.OrdinalIgnoreCase);

        _skipExtensions = new HashSet<string>(
            _settings.Defaults.SkipIndexExtensions,
            StringComparer.OrdinalIgnoreCase);
    }

    public void Close() => Current = null;

    public bool IsIgnored(string fullPath)
    {
        if (Current is null) return true;
        if (_skipExtensions.Contains(Path.GetExtension(fullPath))) return true;
        var rel = ToRepoRelative(fullPath);
        var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => _ignoreNames.Contains(p));
    }

    public IEnumerable<string> EnumerateFiles()
    {
        if (Current is null) yield break;
        var stack = new Stack<string>();
        stack.Push(Current.RootPath);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] subDirs = Array.Empty<string>();
            string[] files = Array.Empty<string>();
            try
            {
                subDirs = Directory.GetDirectories(dir);
                files = Directory.GetFiles(dir);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to enumerate {Dir}", dir);
            }

            foreach (var sub in subDirs)
            {
                if (!IsIgnoredName(Path.GetFileName(sub)))
                    stack.Push(sub);
            }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (!IsIgnoredName(name) && !_skipExtensions.Contains(Path.GetExtension(name)))
                    yield return file;
            }
        }
    }

    private bool IsIgnoredName(string name) => _ignoreNames.Contains(name);

    public IEnumerable<FileNode> GetChildren(string directoryPath)
    {
        var nodes = new List<FileNode>();
        if (!Directory.Exists(directoryPath)) return nodes;

        try
        {
            foreach (var dir in Directory.GetDirectories(directoryPath).OrderBy(d => d))
            {
                var name = Path.GetFileName(dir);
                if (IsIgnoredName(name)) continue;
                var node = new FileNode { Name = name, FullPath = dir, IsDirectory = true };
                node.Children.Add(new FileNode { IsPlaceholder = true });
                nodes.Add(node);
            }
            foreach (var file in Directory.GetFiles(directoryPath).OrderBy(f => f))
            {
                var name = Path.GetFileName(file);
                if (IsIgnoredName(name)) continue;
                nodes.Add(new FileNode { Name = name, FullPath = file, IsDirectory = false });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list children of {Dir}", directoryPath);
        }

        return nodes;
    }

    public bool IsWithinRepo(string fullPath)
    {
        if (Current is null) return false;
        var root = Path.GetFullPath(Current.RootPath)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(fullPath);
        return target.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFullPath(Current.RootPath), target, StringComparison.OrdinalIgnoreCase);
    }

    public string ToRepoRelative(string fullPath)
    {
        if (Current is null) return fullPath;
        return Path.GetRelativePath(Current.RootPath, Path.GetFullPath(fullPath));
    }

    public string ToAbsolute(string repoRelativePath)
    {
        if (Current is null) return repoRelativePath;
        if (Path.IsPathRooted(repoRelativePath)) return Path.GetFullPath(repoRelativePath);
        return Path.GetFullPath(Path.Combine(Current.RootPath, repoRelativePath));
    }
}
