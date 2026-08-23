using LocalCodingIntelligence.Models;

namespace LocalCodingIntelligence.Services;

public record ModelDescriptor(string Alias, string Id, bool IsCached);

public interface IFoundryLocalService
{
    Task InitializeAsync(IProgress<string> status, CancellationToken ct);

    IReadOnlyList<ModelDescriptor> AvailableModels { get; }
    ModelDescriptor? ActiveModel { get; }
    string DeviceLabel { get; }
    bool IsReady { get; }

    Task LoadModelAsync(string alias, IProgress<double> download, IProgress<string> status,
        CancellationToken ct);

    IAsyncEnumerable<string> StreamChatAsync(IReadOnlyList<ChatMessage> messages,
        CancellationToken ct);

    Task UnloadAsync();
}
