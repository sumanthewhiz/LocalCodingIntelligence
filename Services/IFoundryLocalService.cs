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

    // ---- Embeddings (semantic retrieval) ----
    /// <summary>True once an embedding model is loaded and ready to produce vectors.</summary>
    bool EmbeddingReady { get; }
    /// <summary>Output dimension of the loaded embedding model (0 until ready).</summary>
    int EmbeddingDimension { get; }
    /// <summary>Human-readable label of the embedding model + device.</summary>
    string EmbeddingModelLabel { get; }

    /// <summary>
    /// Loads the on-device embedding model (CPU/NPU, never GPU-only). Safe to call more than
    /// once; subsequent calls are no-ops once ready. Failures leave EmbeddingReady false so the
    /// app degrades to trigram-only search rather than erroring.
    /// </summary>
    Task InitializeEmbeddingsAsync(string alias, IProgress<string>? status, CancellationToken ct);

    /// <summary>Embeds a batch of texts into L2-normalized vectors (empty if not ready).</summary>
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);

    Task UnloadAsync();
}
