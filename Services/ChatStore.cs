using System.Text.Json;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class ChatStore : IChatStore
{
    private readonly ISettingsService _settings;
    private readonly ILogger<ChatStore> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public ChatSession Session { get; private set; } = new();

    public ChatStore(ISettingsService settings, ILogger<ChatStore> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    private string PathFor(string repoId) =>
        Path.Combine(_settings.RepoDataDir(repoId), "chat.json");

    public async Task LoadAsync(string repoId)
    {
        var path = PathFor(repoId);
        if (!File.Exists(path)) { Session = new ChatSession(); return; }
        try
        {
            await using var fs = File.OpenRead(path);
            Session = await JsonSerializer.DeserializeAsync<ChatSession>(fs) ?? new ChatSession();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load chat for {RepoId}", repoId);
            Session = new ChatSession();
        }
    }

    public async Task SaveAsync(string repoId)
    {
        var path = PathFor(repoId);
        try
        {
            var persistable = new ChatSession
            {
                RollingSummary = Session.RollingSummary,
                Messages = Session.Messages.Where(m => !m.IsTransient).ToList()
            };
            await using var fs = File.Create(path);
            await JsonSerializer.SerializeAsync(fs, persistable, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save chat for {RepoId}", repoId);
        }
    }

    public void StartNew(string repoId)
    {
        try
        {
            var path = PathFor(repoId);
            if (File.Exists(path))
            {
                var archive = Path.Combine(_settings.RepoDataDir(repoId),
                    $"chat-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
                File.Copy(path, archive, true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to archive chat for {RepoId}", repoId);
        }
        Session = new ChatSession();
    }

    public void Clear() => Session = new ChatSession();
}
