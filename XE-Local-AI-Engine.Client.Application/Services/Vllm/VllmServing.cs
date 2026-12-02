namespace XE_Local_AI_Engine.Client.Services.Vllm;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     The managed vLLM runtime's serving facet: models by record id, served over the coordinator's socket through
///     <see cref="ManagedSocketChatClient" />, offered only while their stored verification matches the current launch.
/// </summary>
/// <remarks>
///     Every lease goes through <see cref="VllmManagedExternalEndpoint" />, so the coordinator's grant check decides what serves. Warming is
///     a no-op for every intent, as the external provider's warm is today: only a turn or a send starts the server.
/// </remarks>
public sealed class VllmServing : IRuntimeServing
{
    private const string UnloadReason = "its model was unloaded";

    private readonly VllmServerCoordinator _coordinator;
    private readonly IManagedExternalEndpoint _endpoint;
    private readonly VllmModelStore _models;
    private readonly IVllmRuntimeService _runtime;
    private readonly TimeProvider _time;

    public VllmServing(VllmModelStore models,
        VllmServerCoordinator coordinator,
        IManagedExternalEndpoint endpoint,
        IVllmRuntimeService runtime,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(time);
        _models = models;
        _coordinator = coordinator;
        _endpoint = endpoint;
        _runtime = runtime;
        _time = time;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    /// <inheritdoc />
    /// <remarks>The wire id is the record id (the served model name); a turn's lease is found under the routing id.</remarks>
    public IChatClient OpenChatClient(string artifactKey, ModelResidencyIntent intent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        return new ManagedSocketChatClient(_endpoint, RuntimeModelId.Format(RuntimeIds.Vllm, artifactKey), artifactKey, _ =>
            ValueTask.FromResult(_models.ServingDescriptorOrNull(artifactKey)
                                 ?? throw new ExternalProviderModelUnavailableException("This vLLM model is not verified on this node. Verify it on the Models page first.")));
    }

    /// <inheritdoc />
    /// <remarks>vLLM embeddings are not served this round.</remarks>
    public IEmbeddingGenerator<string, Embedding<float>>? OpenEmbeddingGenerator(string artifactKey, ModelResidencyIntent intent) =>
        null;

    public Task<RuntimeModelBehaviour?> GetBehaviourAsync(string artifactKey, CancellationToken ct)
    {
        if (_models.FindEntry(artifactKey) is not { } entry)
        {
            return Task.FromResult<RuntimeModelBehaviour?>(null);
        }

        var offered = Offered(artifactKey);
        var capabilities = entry.Capabilities;
        return Task.FromResult<RuntimeModelBehaviour?>(new RuntimeModelBehaviour
        {
            MaxContextTokens = entry.MaxModelLen,
            Tools = capabilities.HasFlag(VllmModelCapabilities.Tools),
            Vision = capabilities.HasFlag(VllmModelCapabilities.Vision),
            Reasoning = capabilities.HasFlag(VllmModelCapabilities.Reasoning),
            // Native reasoning is a llama.cpp chat-template concept; vLLM reasoning is declared and switched per request.
            NativeReasoning = false,
            ThinkingSwitch = capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch),
            ReasoningBudgetEnforceable = offered?.ThinkingBudget ?? false,
            ServesEmbeddings = false,
            Offerable = offered is not null,
            NotOfferableReason = offered is null ? NotOfferableReason(artifactKey) : null
        });
    }

    public Task<IReadOnlyList<LocalModelDescriptor>> ListOfferableAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([.. _models.ListOffered().Select(ToListing)]);

    public Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
    {
        var ready = VllmModelStore.IsRuntimeReady(_runtime.GetStatus());
        return Task.FromResult(new ModelProviderHealth
        {
            ProviderName = RuntimeIds.Vllm,
            IsHealthy = ready,
            ObservedAt = _time.GetUtcNow(),
            Diagnostics = ready ? [] : ["The vLLM runtime is not installed, or this build needs an update of it. Install it in Node Settings."]
        });
    }

    /// <inheritdoc />
    /// <remarks>A no-op for every intent: keep-warm must never respawn a server that yielded the GPU, and a turn starts it on its lease.</remarks>
    public Task WarmAsync(string artifactKey, ModelResidencyIntent intent, CancellationToken ct) =>
        Task.CompletedTask;

    /// <inheritdoc />
    /// <remarks>Stops the server only when it serves this model and no turn holds it.</remarks>
    public Task UnloadAsync(string artifactKey, CancellationToken ct) =>
        _coordinator.TryStopServingAsync(artifactKey, UnloadReason, ct);

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The delete was refused (a turn holds the model, or its records cannot be read); the message is user-safe.</exception>
    public async Task<bool> DeleteAsync(string artifactKey, CancellationToken ct)
    {
        if (_models.FindEntry(artifactKey) is null)
        {
            return false;
        }

        var result = await _models.DeleteAsync(artifactKey, ct);
        return result.Outcome switch
        {
            VllmActionOutcome.Completed => true,
            VllmActionOutcome.NotFound => false,
            _ => throw new InvalidOperationException(result.Message ?? "The vLLM model could not be deleted.")
        };
    }

    /// <inheritdoc />
    /// <remarks>The catalog's declared window: the server is launched with exactly it.</remarks>
    public Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string artifactKey, CancellationToken ct) =>
        Task.FromResult(_models.FindEntry(artifactKey) is { MaxModelLen: > 0 } entry
            ? new LocalModelRuntimeInfo
            {
                EffectiveContextTokens = entry.MaxModelLen
            }
            : null);

    public async ValueTask<IManagedExternalLease?> AcquireTurnLeaseAsync(string artifactKey, CancellationToken ct) =>
        await _endpoint.AcquireAsync(artifactKey, ct);

    private static LocalModelDescriptor ToListing(ExternalProviderModelDescriptor model)
    {
        var capabilities = new List<string>(capacity: 4)
        {
            "completion"
        };
        if (model.SupportsTools)
        {
            capabilities.Add("tools");
        }

        if (model.SupportsReasoning)
        {
            capabilities.Add("thinking");
        }

        if (model.SupportsVision)
        {
            capabilities.Add("vision");
        }

        return new LocalModelDescriptor
        {
            ModelName = RuntimeModelId.Format(RuntimeIds.Vllm, model.WireId),
            ProviderName = EngineRuntimeModelProvider.Name,
            RuntimeId = RuntimeIds.Vllm,
            ArtifactKey = model.WireId,
            DisplayName = model.DisplayName,
            // Every vLLM model, catalog or operator-added, is downloaded from a pinned Hugging Face revision.
            Origin = LocalModelOrigin.HuggingFace,
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = model.ContextLength,
            IsToolCapable = model.SupportsTools,
            IsReasoningCapable = model.SupportsReasoning,
            IsMultimodalCapable = model.SupportsVision,
            Capabilities = capabilities
        };
    }

    private ExternalProviderModelDescriptor? Offered(string artifactKey) =>
        _models.ListOffered().FirstOrDefault(model => string.Equals(model.WireId, artifactKey, StringComparison.Ordinal));

    private string NotOfferableReason(string artifactKey) =>
        _models.InvalidReasonOrNull(artifactKey)
        ?? _models.MissingReasonOrNull(artifactKey)
        ?? "This vLLM model is not downloaded and verified on this node, or the vLLM runtime is not ready.";
}
