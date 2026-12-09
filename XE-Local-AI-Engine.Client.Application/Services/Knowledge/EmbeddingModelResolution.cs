namespace XE_Local_AI_Engine.Client.Services.Knowledge;

using XE_Local_AI_Engine.Providers.Abstractions.Contracts;

/// <summary>The outcome of one <see cref="IEmbeddingModelResolver.ResolveAsync" /> call.</summary>
/// <remarks>
///     <see cref="IsConfident" /> marks a REAL resolution (an installed model matched the pinned or configured name, or,
///     only while nothing is pinned, a fallback GGUF) against a degrade-to-configured-name outcome. A non-confident name
///     is never a vector identity: comparing stored vectors against a mere fallback misclassifies every document as
///     stale during a transient provider outage.
/// </remarks>
public sealed class EmbeddingModelResolution
{
    /// <summary>The routing id to hand to the embedding generator and the provider.</summary>
    public required string RoutingModelId { get; init; }

    /// <summary>The model's artifact key: the vector identity stored documents carry (re-pinning the same model never changes it), and the supervisor's key.</summary>
    public required string ArtifactKey { get; init; }

    /// <summary>Whether an installed model was actually matched (as opposed to a bare fallback).</summary>
    public required bool IsConfident { get; init; }

    /// <summary>
    ///     Whether a stored embedding-model pin names a model that is not installed. Never confident; search reports it as
    ///     <see cref="KnowledgeSearchDegradation.EmbedderChanged" /> rather than embedding with another model.
    /// </summary>
    public bool PinnedModelMissing { get; init; }

    /// <summary>
    ///     Whether the stored embedding-model pin is a stale id (not a routing id this node can route). Never confident; search
    ///     reports it as its own degradation, asking for the embedding model to be re-selected, and nothing is embedded.
    /// </summary>
    public bool PinnedModelStale { get; init; }

    /// <summary>
    ///     Whether the provider's installed inventory was read. A non-confident resolution with a read inventory PROVES no
    ///     usable embedder is installed; without one (provider down, timeout) nothing is known.
    /// </summary>
    public bool InventoryRead { get; init; }

    /// <summary>Content-free fingerprint of the matched immutable installed-inventory record.</summary>
    public string RevisionFingerprint { get; init; } = "unresolved";

    /// <summary>The matched model's GGUF <c>pooling_type</c> (<see cref="LocalModelDescriptor.PoolingType" />), or null when it declares none.</summary>
    public long? PoolingType { get; init; }
}
