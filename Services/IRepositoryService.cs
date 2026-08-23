using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

public interface IRepositoryService
{
    RepositoryState? Current { get; }
    void Open(string rootPath);
    void Close();
    bool IsIgnored(string fullPath);
    IEnumerable<string> EnumerateFiles();
    IEnumerable<FileNode> GetChildren(string directoryPath);
    bool IsWithinRepo(string fullPath);
    string ToRepoRelative(string fullPath);
    string ToAbsolute(string repoRelativePath);
}
