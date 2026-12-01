namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

/// <summary>
///     llama-server implementation of the provider-neutral <see cref="ILocalModelProvider" /> boundary, mapping the
///     contract onto the process supervisor and the GGUF model store. <see cref="ProviderName" /> is the llama.cpp runtime id.
/// </summary>
/// <remarks>
///     <see cref="CreateChatClient" />/<see cref="CreateEmbeddingGenerator" /> return DEFERRED clients that ensure-run
///     the right <c>(model, role)</c> process on first use, so cold start is a normal first-token delay rather than a
///     blocking sync factory call, and the selection's <see cref="LocalModelSelection.ProviderName" /> must equal
///     <see cref="ProviderName" />. GGUF acquisition is owned by <see cref="IGgufModelStore" />:
///     <see cref="PullModelAsync" />/<see cref="DeleteModelAsync" /> route into its download and delete surface.
/// </remarks>
public sealed class LlamaServerLocalModelProvider : ILocalModelProvider
{
    private readonly IGgufModelStore _modelStore;
    private readonly TimeSpan _chatNetworkTimeout;
    private readonly TimeSpan _embeddingNetworkTimeout;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly ITokenEstimatorCalibrationScheduler _calibrationScheduler;
    private readonly ILlamaServerEndpointBinding? _endpointBinding;
    private readonly TimeProvider _timeProvider;
    private readonly ILlamaServerNativeClient? _nativeClient;
    private readonly ILogger? _chatClientLogger;

    /// <summary>Creates the provider over the process supervisor and the GGUF model store.</summary>
    /// <remarks>
    ///     The supervisor options supply the explicit per-call HTTP network timeouts the deferred chat and embedding
    ///     clients pin on the built OpenAI client, a null options bag falling back to the default policy. Chat and
    ///     embedding take SEPARATE values on purpose: a chat call also carries the invocation deadline, an embedding
    ///     call has no other bound. The native client lets a chat client count a round's reasoning tokens; without it they stay unreported.
    /// </remarks>
    public LlamaServerLocalModelProvider(ILlamaServerProcessSupervisor supervisor,
        IGgufModelStore modelStore,
        TimeProvider timeProvider,
        LlamaServerSupervisorOptions? options = null,
        ITokenEstimatorCalibrationScheduler? calibrationScheduler = null,
        ILlamaServerEndpointBinding? endpointBinding = null,
        ILlamaServerNativeClient? nativeClient = null,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(modelStore);
        _modelStore = modelStore;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        var resolvedOptions = options ?? new LlamaServerSupervisorOptions();
        _chatNetworkTimeout = resolvedOptions.HttpNetworkTimeout;
        _embeddingNetworkTimeout = resolvedOptions.EmbeddingHttpNetworkTimeout;
        _calibrationScheduler = calibrationScheduler ?? new NullTokenEstimatorCalibrationScheduler();
        _endpointBinding = endpointBinding;
        _nativeClient = nativeClient;
        _chatClientLogger = loggerFactory?.CreateLogger<DeferredLlamaServerChatClient>();
    }

    /// <inheritdoc />
    public string ProviderName => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public async Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            var processHealths = await _supervisor.CheckHealthAsync(ct).ConfigureAwait(false);

            // The provider is healthy iff the supervisor is operational (it answered the aggregation). Per-process
            // detail is surfaced for diagnostics; an empty list means "operational, no processes loaded yet".
            var diagnostics = processHealths.Count == 0
                ? new[]
                {
                    "llama-server supervisor is operational with no loaded models."
                }
                : processHealths
                  .Select(static health =>
                      $"{health.ModelName} ({health.Role}): {(health.IsResponsive ? "responsive" : "unresponsive")} — {health.Detail}")
                  .ToArray();

            return new ModelProviderHealth
            {
                ProviderName = ProviderName,
                IsHealthy = true,
                ObservedAt = _timeProvider.GetUtcNow(),
                Diagnostics = diagnostics
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ModelProviderHealth
            {
                ProviderName = ProviderName,
                IsHealthy = false,
                ObservedAt = _timeProvider.GetUtcNow(),
                Diagnostics = [exception.Message]
            };
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LocalModelDescriptor>> ListModelsAsync(CancellationToken ct)
    {
        return _modelStore.ListInstalledModelsAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Delegates to the GGUF model store's <see cref="IGgufModelStore.EnsureModelAsync" />. The bare model name is parsed into a
    ///     <see cref="GgufModelRequest" /> via the shared <see cref="GgufModelName" /> convention (<c>{repo}[:{quant}]</c>);
    ///     the store reports byte/status <see cref="PullProgress" /> 1:1.
    /// </remarks>
    public Task PullModelAsync(string modelName, IProgress<PullProgress>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        var request = GgufModelName.Parse(modelName);
        return _modelStore.EnsureModelAsync(request, progress, ct);
    }

    /// <inheritdoc />
    /// <remarks>Delegates to the GGUF model store's <see cref="IGgufModelStore.DeleteModelAsync" /> (file + registry entry).</remarks>
    public Task DeleteModelAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return _modelStore.DeleteModelAsync(modelName, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Warm-up is intentionally chat-only: it targets the interactive path. Pre-spawning embedding and reranker
    ///     processes would consume shared loaded-process slots for work that may never arrive; those roles remain
    ///     demand-started by their respective clients.
    /// </remarks>
    public async Task WarmModelAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        await _supervisor.EnsureRunningAsync(modelName, ModelRole.Chat, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task WarmModelAsync(string modelName, ModelResidencyIntent intent, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        await _supervisor.EnsureRunningAsync(modelName, ModelRole.Chat, intent, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Reports the running CHAT process's effective context window (the launched <c>-c</c> as clamped by the server,
    ///     read from <c>/props</c>). Returns <see langword="null" /> when no chat process is running for the model or its
    ///     effective context could not be read — the caller then falls back to the app-side default window. Synchronous
    ///     in-memory read on the supervisor; wrapped in a completed task to satisfy the async contract.
    /// </remarks>
    public Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        var info = _supervisor.GetRuntimeInfo(modelName, ModelRole.Chat);
        return Task.FromResult(info is null
            ? null
            : new LocalModelRuntimeInfo
            {
                EffectiveContextTokens = info.EffectiveContextTokens,
                ExpertsOffloaded = info.ExpertsOffloaded
            });
    }

    /// <inheritdoc />
    public async Task UnloadModelAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        // A model may have chat, embedding, and reranker processes; evict every defined role. Eviction is idempotent.
        await _supervisor.EvictAllRolesAsync(modelName, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IChatClient CreateChatClient(LocalModelSelection selection)
    {
        ValidateSelection(selection);
        return OpenChatClient(selection.ModelName, selection.ResidencyIntent);
    }

    /// <inheritdoc />
    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(LocalModelSelection selection)
    {
        ValidateSelection(selection);
        return OpenEmbeddingGenerator(selection.ModelName, selection.ResidencyIntent);
    }

    /// <summary>Opens the deferred chat client for the GGUF named <paramref name="modelName" />, the registry key the supervisor runs it under.</summary>
    public IChatClient OpenChatClient(string modelName, ModelResidencyIntent intent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return new DeferredLlamaServerChatClient(_supervisor, modelName, _chatNetworkTimeout, _calibrationScheduler, _endpointBinding, intent,
            _nativeClient, _chatClientLogger);
    }

    /// <summary>Opens the deferred embedding generator for the GGUF named <paramref name="modelName" />, the registry key the supervisor runs it under.</summary>
    public IEmbeddingGenerator<string, Embedding<float>> OpenEmbeddingGenerator(string modelName, ModelResidencyIntent intent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return new DeferredLlamaServerEmbeddingGenerator(_supervisor, modelName, _embeddingNetworkTimeout, intent);
    }

    private void ValidateSelection(LocalModelSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (string.IsNullOrWhiteSpace(selection.ModelName))
        {
            throw new ArgumentException("Model selection must include a model name.", nameof(selection));
        }

        if (string.IsNullOrWhiteSpace(selection.ProviderName))
        {
            throw new ArgumentException("Model selection must include a provider name.", nameof(selection));
        }

        if (!string.Equals(selection.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Provider selection '{selection.ProviderName}' does not match '{ProviderName}'.", nameof(selection));
        }
    }
}
