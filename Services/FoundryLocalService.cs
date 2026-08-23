using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;
using BetalgoChatMessage = Betalgo.Ranul.OpenAI.ObjectModels.RequestModels.ChatMessage;
using AppChatMessage = LocalCodingIntelligence.Models.ChatMessage;
using AppChatRole = LocalCodingIntelligence.Models.ChatRole;

namespace LocalCodingIntelligence.Services;

/// <summary>
/// Foundry Local integration. Runs 100% on-device via the native chat client.
/// Only CPU/NPU execution providers are registered; GPU-only EPs are skipped.
/// </summary>
public class FoundryLocalService : IFoundryLocalService
{
    private readonly ISettingsService _settings;
    private readonly ILogger<FoundryLocalService> _logger;

    private FoundryLocalManager? _mgr;
    private ICatalog? _catalog;
    private IModel? _loadedModel;
    private OpenAIChatClient? _chatClient;
    private IModel? _embeddingModel;
    private OpenAIEmbeddingClient? _embeddingClient;
    private readonly List<ModelDescriptor> _models = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _embedGate = new(1, 1);

    public IReadOnlyList<ModelDescriptor> AvailableModels => _models;
    public ModelDescriptor? ActiveModel { get; private set; }
    public string DeviceLabel { get; private set; } = "Not initialized";
    public bool IsReady { get; private set; }

    public bool EmbeddingReady { get; private set; }
    public int EmbeddingDimension { get; private set; }
    public string EmbeddingModelLabel { get; private set; } = "None";

    public FoundryLocalService(ISettingsService settings, ILogger<FoundryLocalService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task InitializeAsync(IProgress<string> status, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            status.Report("Initializing Foundry Local...");
            var config = new Configuration
            {
                AppName = "LocalCodingIntelligence",
                LogLevel = Microsoft.AI.Foundry.Local.LogLevel.Information
            };
            await FoundryLocalManager.CreateAsync(config, _logger, ct);
            _mgr = FoundryLocalManager.Instance;

            // Register NPU execution providers only when the user prefers NPU. The default
            // (CPU) needs no EP download - the generic-cpu model variant runs on the built-in
            // CPU provider - which keeps first-run fast and avoids pulling large EP packages.
            try
            {
                bool preferNpu = string.Equals(_settings.Defaults.PreferredDevice, "NPU",
                    StringComparison.OrdinalIgnoreCase);
                if (preferNpu)
                {
                    var eps = _mgr.DiscoverEps();
                    bool hasNpu = eps.Any(ep => IsNpu(ep.Name));
                    DeviceLabel = hasNpu ? "NPU" : "CPU";
                    // Register only CPU/NPU providers (skip CUDA/TensorRT - GPU only).
                    var allowed = eps.Where(ep => IsCpuOrNpu(ep.Name)).Select(ep => ep.Name).ToList();
                    if (allowed.Count > 0)
                    {
                        status.Report($"Registering execution providers ({DeviceLabel})...");
                        await _mgr.DownloadAndRegisterEpsAsync(allowed, (epName, percent) =>
                            status.Report($"EP {epName}: {percent:F0}%"), ct);
                    }
                }
                else
                {
                    DeviceLabel = "CPU";
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "EP discovery/registration failed; continuing on CPU.");
                DeviceLabel = "CPU";
            }

            status.Report("Loading model catalog...");
            _catalog = await _mgr.GetCatalogAsync(ct);
            await RefreshModelListAsync(ct);
            IsReady = true;
            status.Report("Foundry Local ready.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Foundry Local initialization failed.");
            DeviceLabel = "Unavailable";
            IsReady = false;
            status.Report($"Foundry Local unavailable: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshModelListAsync(CancellationToken ct)
    {
        _models.Clear();
        if (_catalog is null) return;

        var wanted = new List<string> { _settings.Defaults.DefaultModelAlias };
        wanted.AddRange(_settings.Defaults.AlternateModelAliases);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var alias in wanted)
        {
            if (string.IsNullOrWhiteSpace(alias) || !seen.Add(alias)) continue;
            try
            {
                var model = await _catalog.GetModelAsync(alias, ct);
                if (model is null) continue;
                bool cached = false;
                try { cached = await IsCachedAsync(model, ct); } catch { }
                _models.Add(new ModelDescriptor(alias, GetModelId(model), cached));
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex, "Model alias not available: {Alias}", alias);
            }
        }
    }

    private static async Task<bool> IsCachedAsync(IModel model, CancellationToken ct)
    {
        if (model is Model concrete)
            return await concrete.IsCachedAsync(ct);
        return false;
    }

    private static string GetModelId(IModel model)
    {
        try { return (string?)((dynamic)model).Id ?? "model"; }
        catch { return "model"; }
    }

    private static bool IsNpu(string epName) =>
        epName.Contains("QNN", StringComparison.OrdinalIgnoreCase)
        || epName.Contains("OpenVINO", StringComparison.OrdinalIgnoreCase)
        || epName.Contains("Vitis", StringComparison.OrdinalIgnoreCase)
        || epName.Contains("NPU", StringComparison.OrdinalIgnoreCase);

    private static bool IsCpuOrNpu(string epName)
    {
        if (epName.Contains("CUDA", StringComparison.OrdinalIgnoreCase)) return false;
        if (epName.Contains("TensorRT", StringComparison.OrdinalIgnoreCase)) return false;
        return IsNpu(epName) || epName.Contains("CPU", StringComparison.OrdinalIgnoreCase);
    }

    public async Task LoadModelAsync(string alias, IProgress<double> download,
        IProgress<string> status, CancellationToken ct)
    {
        if (!IsReady || _catalog is null)
            throw new InvalidOperationException("Foundry Local is not initialized.");

        await _gate.WaitAsync(ct);
        try
        {
            if (_loadedModel is not null)
            {
                try { await _loadedModel.UnloadAsync(ct); } catch { }
                _loadedModel = null;
                _chatClient = null;
            }

            status.Report($"Resolving model {alias}...");
            var model = await _catalog.GetModelAsync(alias, ct)
                ?? throw new InvalidOperationException($"Model '{alias}' not found in catalog.");

            // Pick device-specific variants in preference order (CPU/NPU only; never GPU-exclusive).
            // Some devices ship a non-loadable NPU variant (e.g. QNN "Protobuf parsing failed"),
            // so we try each candidate and fall back to the next until one downloads AND loads.
            var candidates = OrderVariantsByPreference(model);

            if (candidates.Count == 0)
            {
                // No per-variant metadata available: let the SDK auto-select.
                status.Report($"Downloading {alias}...");
                await model.DownloadAsync(p => download.Report(p), ct);
                status.Report($"Loading {alias}...");
                await model.LoadAsync(ct);
                _chatClient = await model.GetChatClientAsync(ct);
                _loadedModel = model;
                ActiveModel = new ModelDescriptor(alias, GetModelId(model), true);
                _settings.Settings.SelectedModelAlias = alias;
                status.Report($"Model {alias} loaded on {DeviceLabel}.");
                return;
            }

            Exception? lastError = null;
            foreach (var variant in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var device = DeviceOf(variant);
                try
                {
                    model.SelectVariant(variant);

                    status.Report($"Downloading {alias} ({device})...");
                    await model.DownloadAsync(p => download.Report(p), ct);

                    status.Report($"Loading {alias} ({device})...");
                    await model.LoadAsync(ct);

                    _chatClient = await model.GetChatClientAsync(ct);
                    _loadedModel = model;
                    DeviceLabel = device.ToString().ToUpperInvariant();
                    ActiveModel = new ModelDescriptor(alias, variant.Id, true);
                    _settings.Settings.SelectedModelAlias = alias;
                    status.Report($"Model {alias} loaded on {DeviceLabel}.");
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    _logger.LogWarning(ex, "Variant {Id} ({Device}) failed to load; trying next.",
                        variant.Id, device);
                    status.Report($"{device} variant failed; trying fallback...");
                }
            }

            throw new InvalidOperationException(
                $"No CPU/NPU variant of '{alias}' could be loaded on this device." +
                (lastError is not null ? $" Last error: {lastError.Message}" : string.Empty), lastError);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns the model's CPU/NPU variants ordered by the configured device preference.
    /// GPU-only variants are excluded to honor the on-device CPU/NPU constraint.
    /// An empty list means no per-variant metadata was available (caller should auto-select).
    /// </summary>
    private List<IModel> OrderVariantsByPreference(IModel model)
    {
        var variants = model.Variants;
        if (variants is null || variants.Count == 0)
            return new List<IModel>();

        var usable = variants
            .Where(v => DeviceOf(v) is DeviceType.CPU or DeviceType.NPU)
            .ToList();
        if (usable.Count == 0)
            return new List<IModel>();

        bool preferNpu = string.Equals(_settings.Defaults.PreferredDevice, "NPU",
            StringComparison.OrdinalIgnoreCase);

        int Rank(IModel v) => DeviceOf(v) switch
        {
            DeviceType.NPU => preferNpu ? 0 : 1,
            DeviceType.CPU => preferNpu ? 1 : 0,
            _ => 2
        };

        return usable
            .OrderBy(Rank)
            .ThenBy(v => v.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static DeviceType DeviceOf(IModel variant)
    {
        try { return variant.Info?.Runtime?.DeviceType ?? DeviceType.Invalid; }
        catch { return DeviceType.Invalid; }
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        IReadOnlyList<AppChatMessage> messages,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var client = _chatClient
            ?? throw new InvalidOperationException("No model is loaded.");

        var flMessages = messages
            .Select(m => new BetalgoChatMessage(ToRole(m.Role), m.Content))
            .ToList();

        var stream = client.CompleteChatStreamingAsync(flMessages, ct);
        await foreach (var chunk in stream.WithCancellation(ct))
        {
            var content = chunk.Choices?.FirstOrDefault()?.Message?.Content;
            if (!string.IsNullOrEmpty(content))
                yield return content;
        }
    }

    private static string ToRole(AppChatRole role) => role switch
    {
        AppChatRole.System => "system",
        AppChatRole.Assistant => "assistant",
        AppChatRole.Tool => "user",
        _ => "user"
    };

    // ---- Embeddings ----

    public async Task InitializeEmbeddingsAsync(string alias, IProgress<string>? status, CancellationToken ct)
    {
        if (EmbeddingReady) return;
        if (!IsReady || _catalog is null)
        {
            _logger.LogInformation("Embeddings: Foundry not ready; skipping.");
            return;
        }

        await _embedGate.WaitAsync(ct);
        try
        {
            if (EmbeddingReady) return;

            status?.Report($"Loading embedding model {alias}...");
            var model = await _catalog.GetModelAsync(alias, ct);
            if (model is null)
            {
                _logger.LogWarning("Embedding model '{Alias}' not found in catalog; semantic search disabled.", alias);
                return;
            }

            // Reuse the CPU/NPU variant preference (never GPU-only).
            var candidates = OrderVariantsByPreference(model);
            Exception? last = null;
            foreach (var variant in candidates.Count > 0 ? candidates : new List<IModel> { model })
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (candidates.Count > 0) model.SelectVariant(variant);
                    await model.DownloadAsync(_ => { }, ct);
                    await model.LoadAsync(ct);
                    _embeddingClient = await model.GetEmbeddingClientAsync(ct);
                    _embeddingModel = model;

                    // Probe once to discover the vector dimension.
                    var probe = await EmbedRawAsync(new[] { "dimension probe" }, ct);
                    EmbeddingDimension = probe.Count > 0 ? probe[0].Length : 0;
                    if (EmbeddingDimension == 0)
                        throw new InvalidOperationException("Embedding probe returned an empty vector.");

                    var dev = candidates.Count > 0 ? DeviceOf(variant).ToString().ToUpperInvariant() : DeviceLabel;
                    EmbeddingModelLabel = $"{alias} ({dev}, {EmbeddingDimension}d)";
                    EmbeddingReady = true;
                    status?.Report($"Embedding model ready: {EmbeddingModelLabel}.");
                    _logger.LogInformation("Embedding model loaded: {Label}", EmbeddingModelLabel);
                    return;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    last = ex;
                    _logger.LogWarning(ex, "Embedding variant failed; trying next.");
                }
            }
            _logger.LogWarning(last, "Could not load embedding model '{Alias}'; semantic search disabled.", alias);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Embedding initialization failed; semantic search disabled.");
        }
        finally
        {
            _embedGate.Release();
        }
    }

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (!EmbeddingReady || _embeddingClient is null || texts.Count == 0)
            return Array.Empty<float[]>();
        var raw = await EmbedRawAsync(texts, ct);
        // L2-normalize so cosine similarity == dot product.
        foreach (var v in raw) Normalize(v);
        return raw;
    }

    private async Task<IReadOnlyList<float[]>> EmbedRawAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        var client = _embeddingClient
            ?? throw new InvalidOperationException("Embedding model is not loaded.");
        var resp = await client.GenerateEmbeddingsAsync(texts, ct);
        if (resp is null || resp.Successful != true || resp.Data is null)
            throw new InvalidOperationException(
                "Embedding request failed: " + (resp?.Error?.Message ?? "unknown error"));

        // Preserve input order via Index.
        var byIndex = new float[texts.Count][];
        int fallback = 0;
        foreach (var d in resp.Data)
        {
            int idx = d.Index ?? fallback;
            if (idx < 0 || idx >= byIndex.Length) idx = Math.Min(fallback, byIndex.Length - 1);
            var vec = new float[d.Embedding.Count];
            for (int i = 0; i < vec.Length; i++) vec[i] = (float)d.Embedding[i];
            byIndex[idx] = vec;
            fallback++;
        }
        for (int i = 0; i < byIndex.Length; i++) byIndex[i] ??= Array.Empty<float>();
        return byIndex;
    }

    private static void Normalize(float[] v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++) sum += (double)v[i] * v[i];
        if (sum <= 0) return;
        float inv = (float)(1.0 / Math.Sqrt(sum));
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
    }

    public async Task UnloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_loadedModel is not null)
            {
                try { await _loadedModel.UnloadAsync(); } catch { }
                _loadedModel = null;
                _chatClient = null;
                ActiveModel = null;
            }
        }
        finally
        {
            _gate.Release();
        }

        await _embedGate.WaitAsync();
        try
        {
            if (_embeddingModel is not null)
            {
                try { await _embeddingModel.UnloadAsync(); } catch { }
                _embeddingModel = null;
                _embeddingClient = null;
                EmbeddingReady = false;
            }
        }
        finally
        {
            _embedGate.Release();
        }
    }
}
