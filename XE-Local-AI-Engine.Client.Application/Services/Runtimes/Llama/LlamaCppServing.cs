namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

/// <summary>The llama.cpp serving facet, delegating to the llama-server provider and answering behaviour from the installed GGUF descriptors.</summary>
/// <remarks>
///     Keys are the GGUF registry's own; each member matches them as the path it replaces does today (behaviour
///     case-insensitively like the GGUF capability resolver). The listing names every
///     available key by its routing id, whatever characters the key holds; which keys a surface accepts stays that
///     surface's rule.
/// </remarks>
public sealed class LlamaCppServing : IRuntimeServing
{
    private readonly LlamaServerLocalModelProvider _provider;

    public LlamaCppServing(LlamaServerLocalModelProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public IChatClient OpenChatClient(string artifactKey, ModelResidencyIntent intent)
    {
        return _provider.OpenChatClient(artifactKey, intent);
    }

    /// <inheritdoc />
    /// <remarks>llama-server serves embeddings for any GGUF through its embedding role, so this never returns <see langword="null" />.</remarks>
    public IEmbeddingGenerator<string, Embedding<float>>? OpenEmbeddingGenerator(string artifactKey, ModelResidencyIntent intent)
    {
        return _provider.OpenEmbeddingGenerator(artifactKey, intent);
    }

    /// <inheritdoc />
    public async Task<RuntimeModelBehaviour?> GetBehaviourAsync(string artifactKey, CancellationToken ct)
    {
        // Case-insensitive, as GgufModelCapabilityResolver matches today.
        if (await FindInstalledAsync(artifactKey, ct) is not { } model)
        {
            return null;
        }

        // A native-reasoning template reasons on its own channel and has no enable_thinking switch; the two descriptor flags are exclusive.
        return new RuntimeModelBehaviour
        {
            MaxContextTokens = model.MaxContextTokens,
            Tools = model.IsToolCapable,
            Vision = model.IsMultimodalCapable,
            Reasoning = model.IsReasoningCapable || model.IsNativeReasoningCapable,
            NativeReasoning = model.IsNativeReasoningCapable,
            ThinkingSwitch = model.IsReasoningCapable,
            ReasoningBudgetEnforceable = model.ReasoningBudgetEnforceable,
            ServesEmbeddings = true,
            Offerable = model.IsAvailable,
            NotOfferableReason = model.IsAvailable ? null : "The model's GGUF file is not available on this node."
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LocalModelDescriptor>> ListOfferableAsync(CancellationToken ct)
    {
        var installed = await _provider.ListModelsAsync(ct);
        return
        [
            .. installed.Where(static model => model.IsAvailable)
                        .Select(static model => model with
                        {
                            ModelName = RuntimeModelId.Format(RuntimeIds.LlamaCpp, model.ModelName),
                            ProviderName = EngineRuntimeModelProvider.Name,
                            RuntimeId = RuntimeIds.LlamaCpp,
                            ArtifactKey = model.ModelName,
                            ServesEmbeddings = true
                        })
        ];
    }

    /// <inheritdoc />
    public Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
    {
        return _provider.CheckHealthAsync(ct);
    }

    /// <inheritdoc />
    public Task WarmAsync(string artifactKey, ModelResidencyIntent intent, CancellationToken ct)
    {
        return _provider.WarmModelAsync(artifactKey, intent, ct);
    }

    /// <inheritdoc />
    public Task UnloadAsync(string artifactKey, CancellationToken ct)
    {
        return _provider.UnloadModelAsync(artifactKey, ct);
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always: a GGUF is deleted only through the journaled deletion coordinator, which the model deletion service calls.</exception>
    public Task<bool> DeleteAsync(string artifactKey, CancellationToken ct)
    {
        throw new NotSupportedException("A llama.cpp model is deleted through the journaled model deletion, never through its serving facet.");
    }

    /// <inheritdoc />
    public Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string artifactKey, CancellationToken ct)
    {
        return _provider.GetRuntimeInfoAsync(artifactKey, ct);
    }

    /// <inheritdoc />
    public ValueTask<IManagedExternalLease?> AcquireTurnLeaseAsync(string artifactKey, CancellationToken ct)
    {
        return ValueTask.FromResult<IManagedExternalLease?>(null);
    }

    private async Task<LocalModelDescriptor?> FindInstalledAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        var installed = await _provider.ListModelsAsync(ct);
        return installed.FirstOrDefault(model => string.Equals(model.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase));
    }
}
