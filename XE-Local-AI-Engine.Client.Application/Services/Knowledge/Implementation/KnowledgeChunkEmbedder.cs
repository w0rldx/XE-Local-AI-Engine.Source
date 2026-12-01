namespace XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Default <see cref="IKnowledgeChunkEmbedder" />: resolves the embedding model through the engine and creates a
///     generator for the resolved routing id, stamping documents with its artifact key.
/// </summary>
/// <remarks>
///     Reuses the node-local embedding resolution path from <c>EmbeddingPlaybookRetrievalRanker</c> and generates in
///     batches of at most <see cref="KnowledgeBaseOptions.MaxEmbeddingBatchSize" />. Vectors are compared only within one
///     model and dimension, so a count or dimension mismatch, or any transport/model error, surfaces as a content-free
///     <see cref="KnowledgeIngestionException" /> for the pipeline to record as <c>Failed</c>. No chunk text is ever
///     logged.
/// </remarks>
public sealed class KnowledgeChunkEmbedder : IKnowledgeChunkEmbedder
{
    // Fixed, content-free failure reasons: each is persisted on the document row and surfaced verbatim, so it names the
    // in-app affordance that resolves it — never a name the UI does not show.
    internal const string EmbeddingUnavailableReason =
        "No embedding model is installed, so documents cannot be indexed. Use \"Download recommended embedding model\" "
        + "in Node Settings, or install an embedding GGUF from Models → Browse Hugging Face, then retry.";

    // A pinned model is never replaced silently, so installing any embedder is the wrong remedy for a removed one.
    internal const string EmbeddingPinnedModelMissingReason =
        "The embedding model selected for the knowledge base in Node Settings is no longer installed. Reinstall it, or "
        + "choose another embedding model in Node Settings, then retry.";

    internal const string EmbeddingIncompleteReason =
        "The embedding model returned an incomplete result. Ensure the configured embedding model is loaded and retry.";

    // A REACHABLE server that REJECTED the request is a different failure from "no embedding model is installed", and
    // reporting it as the latter sends the user to install a model they have; the non-2xx status separates the two cases.
    internal const string EmbeddingRejectedReason =
        "The embedding model is installed but rejected the request. Check the node logs for the server's response, then retry.";

    // An INSTALLED model whose process died or stopped answering (killed, crashed, respawning) is not a missing model:
    // "install a model" would send the operator to re-download weights they have, so the confident resolution separates it.
    internal const string EmbeddingUnreachableReason =
        "The embedding model is installed but its process stopped or became unreachable. Check the node logs, then retry the document.";

    private readonly KnowledgeBaseOptions _options;
    private readonly ILocalModelProviderResolver _providerResolver;
    private readonly IEmbeddingModelResolver _embeddingModelResolver;
    private readonly IKnowledgeEmbeddingPrefixer _prefixer;
    private readonly ILlamaServerProcessSupervisor _supervisor;

    public KnowledgeChunkEmbedder(ILocalModelProviderResolver providerResolver,
        IEmbeddingModelResolver embeddingModelResolver,
        IKnowledgeEmbeddingPrefixer prefixer,
        IOptions<KnowledgeBaseOptions> options,
        ILlamaServerProcessSupervisor supervisor)
    {
        ArgumentNullException.ThrowIfNull(providerResolver);
        ArgumentNullException.ThrowIfNull(embeddingModelResolver);
        ArgumentNullException.ThrowIfNull(prefixer);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(supervisor);

        _providerResolver = providerResolver;
        _embeddingModelResolver = embeddingModelResolver;
        _prefixer = prefixer;
        _options = options.Value;
        _supervisor = supervisor;
    }

    public async Task<KnowledgeEmbeddingResult> EmbedAsync(IReadOnlyList<string> chunkContents, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chunkContents);
        if (chunkContents.Count == 0)
        {
            // No provider round-trip for empty input; report the configured name as the resolved identity. RunAsync marks
            // a zero-chunk document Failed first, so a document stamped here never reaches Indexed or a vector comparison.
            return new KnowledgeEmbeddingResult
            {
                Vectors = [],
                ResolvedModel = _options.EmbeddingModelName,
                RoutingModelId = _options.EmbeddingModelName,
                VectorIdentity = KnowledgeEmbeddingVectorPolicy.LegacyIdentity,
                Dimension = 0
            };
        }

        var provider = ResolveProvider();

        // Resolve the configured embedding name ONCE to a model actually installed here, and return it so the ingestion lane
        // stamps the exact producing model; the search lane resolves identically, keeping chunk and query vectors comparable.
        var resolution = await _embeddingModelResolver.ResolveAsync(provider, cancellationToken);

        // A pin from before routing ids can never be routed; nothing re-pins it or embeds with another model.
        if (resolution.PinnedModelStale)
        {
            throw new KnowledgeIngestionException(StaleModelReference.Describe("the knowledge base", resolution.RoutingModelId));
        }

        // A removed pinned model can never load; asking for it would only meet a stale eject mark and park the run again.
        if (resolution.PinnedModelMissing)
        {
            throw new KnowledgeIngestionException(EmbeddingPinnedModelMissingReason);
        }

        // Likewise when the inventory answered without any embedder: llama-server cannot load the fallback name either.
        if (!resolution.IsConfident && resolution.InventoryRead && IsLlamaModel(resolution))
        {
            throw new KnowledgeIngestionException(EmbeddingUnavailableReason);
        }

        using var generator = provider.CreateEmbeddingGenerator(new LocalModelSelection
        {
            ModelName = resolution.RoutingModelId,
            ProviderName = EngineRuntimeModelProvider.Name,

            // No user waits on ingestion, so an operator's eject keeps this load out (typed veto) until a user reloads it.
            ResidencyIntent = ModelResidencyIntent.Background
        });

        var batchSize = Math.Max(1, _options.MaxEmbeddingBatchSize);
        var blobs = new List<byte[]>(chunkContents.Count);

        // The vector width comes from this run's first embedding, not a static constant, so any model's native dimension is
        // honored; every later vector is checked against it, and a mismatch is a broken or mixed model that fails the document.
        var dimension = -1;
        string? vectorIdentity = null;
        var retried = false;

        for (var offset = 0; offset < chunkContents.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, chunkContents.Count - offset);
            var batch = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                // Prepend the document-intent prefix only on the text handed to the generator — never into stored content.
                batch.Add(_prefixer.ForDocument(resolution, chunkContents[offset + index]));
            }

            IReadOnlyList<Embedding<float>>? generated = null;
            while (generated is null)
            {
                try
                {
                    generated = await generator.GenerateAsync(batch, options: null, cancellationToken);
                }
                catch (HttpRequestException exception) when (exception.StatusCode is not null)
                {
                    // The server ANSWERED with a non-2xx: it is reachable and the model is loaded, so "install a model" is the
                    // wrong remediation. Carry the exception so KnowledgeIngestionService can log the server's own diagnostic.
                    throw new KnowledgeIngestionException(EmbeddingRejectedReason, exception);
                }
                catch (Exception exception) when (!retried && resolution.IsConfident && exception is HttpRequestException or IOException)
                {
                    // An installed model's process went away mid-document. The generator drops its dead endpoint on this failure
                    // and its next call re-ensures (respawns and waits for) the process, so re-issue this batch ONCE before failing.
                    retried = true;
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
                {
                    // Mirror the ranker's caught set: model not pulled / provider process down / transport error / unregistered
                    // provider name. None of the exception's text is surfaced — only a fixed, content-free reason.
                    throw new KnowledgeIngestionException(resolution.IsConfident ? EmbeddingUnreachableReason : EmbeddingUnavailableReason, exception);
                }
            }

            if (generated.Count != batch.Count)
            {
                throw new KnowledgeIngestionException(EmbeddingIncompleteReason);
            }

            foreach (var vector in generated.Select(embedding => embedding.Vector))
            {
                var transformed = KnowledgeEmbeddingVectorPolicy.Transform(resolution, vector, _options.EmbeddingVectorMode);
                if (dimension < 0)
                {
                    dimension = transformed.Dimension;
                    vectorIdentity = transformed.Identity;
                }
                else if (transformed.Dimension != dimension || !string.Equals(transformed.Identity, vectorIdentity, StringComparison.Ordinal))
                {
                    // Content-free reason (only integer widths) so it is safe to persist and surface to the operator.
                    throw new KnowledgeIngestionException(
                        $"The embedding model returned inconsistent vector dimensions (expected {dimension}, got {transformed.Dimension}). Reindex with a single embedding model.");
                }

                blobs.Add(KnowledgeEmbeddingVectorPolicy.ToBytes(transformed));
            }
        }

        return new KnowledgeEmbeddingResult
        {
            Vectors = blobs,
            ResolvedModel = resolution.ArtifactKey,
            RoutingModelId = resolution.RoutingModelId,
            VectorIdentity = vectorIdentity ?? throw new InvalidOperationException("A non-empty embedding batch produced no vector identity."),
            Dimension = dimension
        };
    }

    public async Task<int?> ResolveEmbeddingContextWindowAsync(CancellationToken cancellationToken)
    {
        try
        {
            var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            var resolution = await _embeddingModelResolver.ResolveAsync(provider, cancellationToken);

            // A non-confident resolution is a bare fallback name, not an actually-installed model — its window is unknown.
            if (!resolution.IsConfident)
            {
                return null;
            }

            var installed = await provider.ListModelsAsync(cancellationToken);
            var descriptor = installed.FirstOrDefault(model =>
                string.Equals(model.ModelName, resolution.RoutingModelId, StringComparison.OrdinalIgnoreCase));

            return descriptor?.MaxContextTokens is int window && window > 0 ? window : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            // Provider process down / transport error / unmapped provider. The window is simply unknown; chunking falls
            // back to the configured token budget. The subsequent embed step surfaces any genuine provider failure.
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A provider request TIMEOUT (TaskCanceledException) the caller did not trigger — treat as an unknown window,
            // exactly like the transport failures above. A genuine caller cancellation falls through and propagates.
            return null;
        }
    }

    public async Task<KnowledgeEmbeddingDescriptor?> ResolveExpectedVectorAsync(CancellationToken cancellationToken)
    {
        try
        {
            var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            var resolution = await _embeddingModelResolver.ResolveAsync(provider, cancellationToken);
            var identity = KnowledgeEmbeddingVectorPolicy.CreateExpectedIdentityOrNull(resolution, _options.EmbeddingVectorMode);
            return identity is null
                ? null
                : new KnowledgeEmbeddingDescriptor
                {
                    ResolvedModel = resolution.ArtifactKey,
                    RoutingModelId = resolution.RoutingModelId,
                    VectorIdentity = identity,
                    Dimension = KnowledgeEmbeddingVectorPolicy.MatryoshkaWidth
                };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<bool> IsEmbeddingModelBlockedAsync(CancellationToken cancellationToken)
    {
        var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
        var resolution = await _embeddingModelResolver.ResolveAsync(provider, cancellationToken);
        if (!IsLlamaModel(resolution))
        {
            return false;
        }

        // An unconfident name may not be the marked model, so a failed inventory reads as blocked; a read inventory without
        // a usable embedder (pinned or not) waits on nothing, and the re-admitted run fails with its missing-model reason.
        return resolution.IsConfident
            ? _supervisor.IsBackgroundLaunchBlocked(resolution.ArtifactKey, ModelRole.Embedding)
            : !resolution.InventoryRead;
    }

    public async Task<bool> IsEmbeddingModelEjectedAsync(CancellationToken cancellationToken)
    {
        // No embedding mark at all: nothing to resolve, so a large import pays no inventory read per document.
        if (!_supervisor.HasBackgroundLaunchBlock(ModelRole.Embedding))
        {
            return false;
        }

        try
        {
            var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            var resolution = await _embeddingModelResolver.ResolveAsync(provider, cancellationToken);
            return resolution.IsConfident && IsLlamaModel(resolution) && _supervisor.IsBackgroundLaunchBlocked(resolution.ArtifactKey, ModelRole.Embedding);
        }
        catch (InvalidOperationException)
        {
            // An unmapped provider is not an eject; the run's embed step reports it with its own reason.
            return false;
        }
    }

    // Eject marks exist only on the llama.cpp supervisor; any other runtime's model never vetoes a background load.
    private static bool IsLlamaModel(EmbeddingModelResolution resolution) =>
        RuntimeModelId.TryParse(resolution.RoutingModelId, out var runtimeId, out _) && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal);

    private ILocalModelProvider ResolveProvider()
    {
        try
        {
            return _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
        }
        catch (InvalidOperationException exception)
        {
            throw new KnowledgeIngestionException(EmbeddingUnavailableReason, exception);
        }
    }
}
