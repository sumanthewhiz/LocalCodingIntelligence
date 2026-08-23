using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

public interface IChatStore
{
    ChatSession Session { get; }
    Task LoadAsync(string repoId);
    Task SaveAsync(string repoId);
    void StartNew(string repoId);
    void Clear();
}
