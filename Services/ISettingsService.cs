using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

public interface ISettingsService
{
    AppSettings Settings { get; }
    AppDefaults Defaults { get; }
    string AppDataRoot { get; }
    string RepoDataDir(string repoId);
    void Load();
    void Save();
}
