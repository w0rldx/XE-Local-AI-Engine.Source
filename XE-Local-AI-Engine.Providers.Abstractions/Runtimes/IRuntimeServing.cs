namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>The serving facet of a runtime: chat, embeddings, behaviour, listing and lifecycle of its models, addressed by artifact key.</summary>
/// <remarks>Every member takes the artifact key, never the routing id: the caller converts once at the runtime boundary.</remarks>
public interface IRuntimeServing : IRuntimeFacet
{
    /// <summary>Opens a chat client whose wire model id is the runtime's own name for the model; the caller maps ids back to the routing id.</summary>
    IChatClient OpenChatClient(string artifactKey, ModelResidencyIntent intent);

    /// <summary>Opens an embedding generator for the model with the caller's residency intent, or <see langword="null" /> when the runtime serves no embeddings for it.</summary>
    IEmbeddingGenerator<string, Embedding<float>>? OpenEmbeddingGenerator(string artifactKey, ModelResidencyIntent intent);

    /// <summary>What the model can do now, or <see langword="null" /> when the runtime does not hold it.</summary>
    Task<RuntimeModelBehaviour?> GetBehaviourAsync(string artifactKey, CancellationToken ct);

    /// <summary>The models the runtime offers now, named by routing id.</summary>
    Task<IReadOnlyList<LocalModelDescriptor>> ListOfferableAsync(CancellationToken ct);

    /// <summary>Whether the runtime can serve requests now.</summary>
    Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct);

    /// <summary>Loads the model ahead of use; a runtime may ignore the request for an intent it does not warm.</summary>
    Task WarmAsync(string artifactKey, ModelResidencyIntent intent, CancellationToken ct);

    /// <summary>Releases the model's loaded weights.</summary>
    Task UnloadAsync(string artifactKey, CancellationToken ct);

    /// <summary>Deletes the model; <see langword="false" /> when the runtime does not hold it.</summary>
    Task<bool> DeleteAsync(string artifactKey, CancellationToken ct);

    /// <summary>Live facts about the running process serving the model, or <see langword="null" /> when unknown.</summary>
    Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string artifactKey, CancellationToken ct);

    /// <summary>Holds the model's server for a whole turn; <see langword="null" /> when the runtime's descriptor needs no turn lease.</summary>
    ValueTask<IManagedExternalLease?> AcquireTurnLeaseAsync(string artifactKey, CancellationToken ct);
}
