namespace XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;

using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Default <see cref="IKnowledgeModelPrewarmer" />: ensures the configured reranker and the llama.cpp embedder are
///     running, on the host stopping token, one warm at a time.
/// </summary>
/// <remarks>
///     Capacity admission happens inside the supervisor. After a failed or refused warm, requests are ignored for
///     <see cref="RetryCooldown" /> so repeated searches do not re-run the admission's VRAM probe; a successful warm
///     sets no cooldown, since re-ensuring a running process is a cheap reuse that also refreshes its idle timestamp.
/// </remarks>
public sealed partial class KnowledgeModelPrewarmer : IKnowledgeModelPrewarmer
{
    /// <summary>Stable EventId of the Warning logged when a companion warm fails or is refused.</summary>
    public const int WarmFailedEventId = 4902;

    internal static readonly TimeSpan RetryCooldown = TimeSpan.FromSeconds(30);

    // Stands in for the model name when the reranker setting itself could not be read.
    private const string RerankerSettingLabel = "the reranker model setting";

    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly ILocalModelProviderResolver _providerResolver;
    private readonly IEmbeddingModelResolver _embeddingModelResolver;
    private readonly KnowledgeBaseOptions _options;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KnowledgeModelPrewarmer> _logger;
    private readonly Lock _gate = new();
    private Task _inflight = Task.CompletedTask;
    private long? _cooldownStartedAt;

    public KnowledgeModelPrewarmer(ILlamaServerProcessSupervisor supervisor,
        ILocalModelProviderResolver providerResolver,
        IEmbeddingModelResolver embeddingModelResolver,
        IOptions<KnowledgeBaseOptions> options,
        INodeRuntimeSettings runtimeSettings,
        IHostApplicationLifetime lifetime,
        TimeProvider timeProvider,
        ILogger<KnowledgeModelPrewarmer> logger)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(providerResolver);
        _providerResolver = providerResolver;
        ArgumentNullException.ThrowIfNull(embeddingModelResolver);
        _embeddingModelResolver = embeddingModelResolver;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _runtimeSettings = runtimeSettings;
        ArgumentNullException.ThrowIfNull(lifetime);
        _lifetime = lifetime;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public void RequestWarm()
    {
        _ = StartWarm();
    }

    /// <summary>Starts a warm unless one is running or the cooldown holds; returns the warm in flight, for tests.</summary>
    internal Task StartWarm()
    {
        lock (_gate)
        {
            if (!_inflight.IsCompleted)
            {
                return _inflight;
            }

            if (_cooldownStartedAt is { } started && _timeProvider.GetElapsedTime(started) < RetryCooldown)
            {
                return _inflight;
            }

            _cooldownStartedAt = null;

            // Task.Run so no part of the warm, not even its synchronous prefix, runs on the caller's thread.
            _inflight = Task.Run(() => WarmAsync(_lifetime.ApplicationStopping), CancellationToken.None);
            return _inflight;
        }
    }

    private async Task WarmAsync(CancellationToken cancellationToken)
    {
        var failed = false;
        string? rerankerModelName = null;
        try
        {
            rerankerModelName = await _runtimeSettings.GetRerankerModelNameAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A failed settings read is a failed warm like a refused spawn: logged, cooled down, and the embedder still warms.
            WarmFailed(_logger, RerankerSettingLabel, ModelRole.Reranker, exception.GetType().Name);
            failed = true;
        }

        if (!string.IsNullOrWhiteSpace(rerankerModelName))
        {
            // Interactive: nothing else cold-loads the reranker, so an operator eject must not keep it out of searches.
            failed |= !await TryEnsureAsync(rerankerModelName, ModelRole.Reranker, ModelResidencyIntent.Interactive, cancellationToken);
        }

        var embedder = await ResolveLlamaCppEmbedderOrNullAsync(cancellationToken);
        if (embedder is not null)
        {
            // Background: an operator's eject keeps the embedder out until a search or a user reloads it.
            failed |= !await TryEnsureAsync(embedder, ModelRole.Embedding, ModelResidencyIntent.Background, cancellationToken);
        }

        if (failed)
        {
            lock (_gate)
            {
                _cooldownStartedAt = _timeProvider.GetTimestamp();
            }
        }
    }

    // The embedder warms only for a llama.cpp model and only under a confidently resolved installed model: the one
    // the search and ingestion lanes embed with, so the warm process is the one they reuse.
    private async Task<string?> ResolveLlamaCppEmbedderOrNullAsync(CancellationToken cancellationToken)
    {
        try
        {
            var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            var resolution = await _embeddingModelResolver.ResolveAsync(provider, cancellationToken);
            // Only a llama.cpp embedder has a supervisor process to warm or reserve, known by its artifact key.
            return resolution.IsConfident
                   && RuntimeModelId.TryParse(resolution.RoutingModelId, out var runtimeId, out _)
                   && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
                ? resolution.ArtifactKey
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WarmFailed(_logger, _options.EmbeddingModelName, ModelRole.Embedding, exception.GetType().Name);
            return null;
        }
    }

    private async Task<bool> TryEnsureAsync(string modelName, ModelRole role, ModelResidencyIntent intent, CancellationToken cancellationToken)
    {
        try
        {
            if (intent == ModelResidencyIntent.Interactive)
            {
                await _supervisor.EnsureRunningAsync(modelName, role, cancellationToken);
            }
            else
            {
                await _supervisor.EnsureRunningAsync(modelName, role, intent, cancellationToken);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown: nothing to report and no cooldown worth setting.
            return true;
        }
        catch (OperatorEjectedException) when (intent == ModelResidencyIntent.Background)
        {
            // The operator's eject held, as asked: not a failed warm, so no Warning and no cooldown.
            WarmVetoed(_logger, modelName, role);
            return true;
        }
        catch (Exception exception)
        {
            WarmFailed(_logger, modelName, role, exception.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(EventId = WarmFailedEventId, Level = LogLevel.Warning,
        Message = "Knowledge companion warm for {ModelName} ({Role}) failed or was refused; searches use fusion order until it runs. Exception type: {ExceptionType}.")]
    private static partial void WarmFailed(ILogger logger, string modelName, ModelRole role, string exceptionType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Knowledge companion warm for {ModelName} ({Role}) skipped: the operator ejected it.")]
    private static partial void WarmVetoed(ILogger logger, string modelName, ModelRole role);
}
