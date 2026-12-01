namespace XE_Local_AI_Engine.Client.Services.Runtimes;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The one local model provider for every model the node serves on its own runtimes, addressed by routing id <c>rt:{runtimeId}/{artifactKey}</c>.</summary>
/// <remarks>
///     Each routing id is parsed once through <see cref="InferenceRuntimeRegistry.TryFindForModel" /> and the runtime's
///     serving facet receives the artifact key; chat clients are wrapped so callers see the routing id while the runtime
///     receives its own wire id. Any other value is stale: the chat factory stays synchronous and the refusal surfaces at
///     the first send, every other member throws <see cref="StaleModelReferenceException" />.
/// </remarks>
public sealed class EngineRuntimeModelProvider : ILocalModelProvider
{
    /// <summary>The provider name of the engine, as listings and routing carry it.</summary>
    public const string Name = "engine";

    /// <summary>The prefix every llama.cpp routing id starts with.</summary>
    public const string LlamaCppIdPrefix = RuntimeModelId.Scheme + RuntimeIds.LlamaCpp + "/";

    private const string RequestSurface = "this request";

    private readonly ILogger<EngineRuntimeModelProvider> _logger;
    private readonly InferenceRuntimeRegistry _registry;
    private readonly TimeProvider _time;

    public EngineRuntimeModelProvider(InferenceRuntimeRegistry registry, TimeProvider time, ILogger<EngineRuntimeModelProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public string ProviderName => Name;

    /// <inheritdoc />
    /// <remarks>Healthy when any runtime is; each runtime's diagnostics are prefixed with its id. A runtime whose probe throws reads unhealthy.</remarks>
    public async Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
    {
        var healths = new List<ModelProviderHealth>(_registry.All.Count);
        foreach (var runtime in _registry.All)
        {
            try
            {
                healths.Add(await runtime.Get<IRuntimeServing>().CheckHealthAsync(ct));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(exception, "Runtime {RuntimeId} could not report its health.", runtime.RuntimeId);
                healths.Add(new ModelProviderHealth
                {
                    ProviderName = runtime.RuntimeId,
                    IsHealthy = false,
                    ObservedAt = _time.GetUtcNow(),
                    Diagnostics = ["The health check failed."]
                });
            }
        }

        return new ModelProviderHealth
        {
            ProviderName = Name,
            IsHealthy = healths.Exists(static health => health.IsHealthy),
            ObservedAt = _time.GetUtcNow(),
            Diagnostics = [.. healths.SelectMany(static health => health.Diagnostics.Select(line => $"{health.ProviderName}: {line}"))]
        };
    }

    /// <inheritdoc />
    /// <remarks>Each runtime lists in isolation: a failing runtime contributes nothing and logs one warning; cancellation propagates.</remarks>
    public async Task<IReadOnlyList<LocalModelDescriptor>> ListModelsAsync(CancellationToken ct)
    {
        var models = new List<LocalModelDescriptor>();
        foreach (var runtime in _registry.All)
        {
            try
            {
                models.AddRange(await runtime.Get<IRuntimeServing>().ListOfferableAsync(ct));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(exception, "Runtime {RuntimeId} could not list its models; its models are left out of this listing.", runtime.RuntimeId);
            }
        }

        return models;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Always: models are added through their runtime on the Models page.</exception>
    public Task PullModelAsync(string modelName, IProgress<PullProgress>? progress, CancellationToken ct)
    {
        throw new InvalidOperationException("Models are not pulled by name. Add models on the Models page.");
    }

    /// <inheritdoc />
    /// <exception cref="KeyNotFoundException">The model's runtime does not hold it.</exception>
    public async Task DeleteModelAsync(string modelName, CancellationToken ct)
    {
        var runtime = await RequireAsync(modelName, ct);
        if (!await runtime.Serving.DeleteAsync(runtime.ArtifactKey, ct))
        {
            throw new KeyNotFoundException($"'{modelName}' is not installed on this node.");
        }
    }

    /// <inheritdoc />
    public Task WarmModelAsync(string modelName, CancellationToken ct)
    {
        return WarmModelAsync(modelName, ModelResidencyIntent.Interactive, ct);
    }

    /// <inheritdoc />
    public async Task WarmModelAsync(string modelName, ModelResidencyIntent intent, CancellationToken ct)
    {
        var runtime = await RequireAsync(modelName, ct);
        await runtime.Serving.WarmAsync(runtime.ArtifactKey, intent, ct);
    }

    /// <inheritdoc />
    public async Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string modelName, CancellationToken ct)
    {
        var runtime = await RequireAsync(modelName, ct);
        return await runtime.Serving.GetRuntimeInfoAsync(runtime.ArtifactKey, ct);
    }

    /// <inheritdoc />
    public async Task UnloadModelAsync(string modelName, CancellationToken ct)
    {
        var runtime = await RequireAsync(modelName, ct);
        await runtime.Serving.UnloadAsync(runtime.ArtifactKey, ct);
    }

    /// <inheritdoc />
    /// <remarks>A stale id yields a client that refuses at its first send with the shared text and an installed suggestion.</remarks>
    public IChatClient CreateChatClient(LocalModelSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!_registry.TryFindForModel(selection.ModelName, out var runtime, out var artifactKey))
        {
            return new StaleChatClient(this, selection.ModelName);
        }

        var serving = runtime.Get<IRuntimeServing>();
        return new RoutingIdChatClient(serving.OpenChatClient(artifactKey, selection.ResidencyIntent), selection.ModelName, artifactKey);
    }

    /// <inheritdoc />
    /// <exception cref="StaleModelReferenceException">The id names no model of a registered runtime.</exception>
    /// <exception cref="InvalidOperationException">The model's runtime serves no embeddings.</exception>
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(LocalModelSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!_registry.TryFindForModel(selection.ModelName, out var runtime, out var artifactKey))
        {
            throw new StaleModelReferenceException(RequestSurface, selection.ModelName);
        }

        return runtime.Get<IRuntimeServing>().OpenEmbeddingGenerator(artifactKey, selection.ResidencyIntent)
               ?? throw new InvalidOperationException($"The {runtime.Descriptor.DisplayName} runtime does not serve embeddings for '{selection.ModelName}'.");
    }

    private async Task<ResolvedModel> RequireAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        if (_registry.TryFindForModel(modelName, out var runtime, out var artifactKey))
        {
            return new ResolvedModel(runtime.Get<IRuntimeServing>(), artifactKey);
        }

        throw new StaleModelReferenceException(RequestSurface, modelName, await StaleModelReference.FindSuggestionAsync(modelName, this, ct));
    }

    /// <summary>A routing id resolved to its runtime's serving facet and the artifact key that facet knows the model by.</summary>
    private sealed class ResolvedModel
    {
        public ResolvedModel(IRuntimeServing serving, string artifactKey)
        {
            Serving = serving;
            ArtifactKey = artifactKey;
        }

        public IRuntimeServing Serving { get; }

        public string ArtifactKey { get; }
    }

    /// <summary>The client handed out for a stale id: it routes nothing and refuses every send with the shared text.</summary>
    private sealed class StaleChatClient : IChatClient
    {
        private readonly EngineRuntimeModelProvider _engine;
        private readonly string _modelName;

        public StaleChatClient(EngineRuntimeModelProvider engine, string modelName)
        {
            _engine = engine;
            _modelName = modelName;
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            throw await RefusalAsync(cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // GetResponseAsync always throws the refusal, so the stream fails at its first MoveNextAsync.
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            return null;
        }

        public void Dispose()
        {
        }

        private async Task<StaleModelReferenceException> RefusalAsync(CancellationToken ct)
        {
            return new StaleModelReferenceException(RequestSurface, _modelName, await StaleModelReference.FindSuggestionAsync(_modelName, _engine, ct));
        }
    }
}
