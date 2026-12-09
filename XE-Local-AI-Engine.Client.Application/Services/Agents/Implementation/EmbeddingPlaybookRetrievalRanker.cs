namespace XE_Local_AI_Engine.Client.Services.Agents.Implementation;

using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Common.Caching;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>
///     Embedding-backed <see cref="IPlaybookRetrievalRanker" />: it ranks candidates by cosine similarity between the
///     node-local embedding of the query and of each candidate's <c>TriggerCondition</c>, or <c>Behavior</c>, with the
///     lexical ranker's own deterministic tiebreak.
/// </summary>
/// <remarks>
///     Embeddings come from the node-local <see cref="ILocalModelProvider" /> ONLY, never a shared or cloud client, so
///     action text and the user turn never leave the node, and candidate vectors live in a RAM-only cache that is
///     never persisted, logged or returned. Config-gated: with no
///     <see cref="PlaybookRetrievalOptions.EmbeddingModelName" /> it delegates to the lexical ranker without
///     constructing a client, and any embedding failure degrades there too, so a send never breaks.
/// </remarks>
public sealed class EmbeddingPlaybookRetrievalRanker : IPlaybookRetrievalRanker
{
    // RAM-only, keyed by action id, version, model, its declared pooling and its weights' revision: the version invalidates an edited
    // action, the model a stale-dimension vector, the pooling and revision one from other weights under the same name. Misses share one round-trip.
    private readonly ByteBudgetedCache<EmbeddingCacheKey, ReadOnlyMemory<float>> _cache;
    private readonly LexicalPlaybookRetrievalRanker _lexical;
    private readonly ILogger<EmbeddingPlaybookRetrievalRanker> _logger;
    private readonly PlaybookRetrievalOptions _options;
    private readonly ILocalModelProviderResolver _providerResolver;

    public EmbeddingPlaybookRetrievalRanker(ILocalModelProviderResolver providerResolver,
        IOptions<PlaybookRetrievalOptions> options,
        LexicalPlaybookRetrievalRanker lexical,
        ILogger<EmbeddingPlaybookRetrievalRanker> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(providerResolver);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(lexical);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _providerResolver = providerResolver;
        _options = options.Value;
        _lexical = lexical;
        _logger = logger;
        _cache = new ByteBudgetedCache<EmbeddingCacheKey, ReadOnlyMemory<float>>(EmbeddingVectorCacheBudget.MaxBytes,
            _options.EmbeddingCacheMaxEntries,
            static (key, vector) => (vector.Length * sizeof(float)) + ((key.Model.Length + (key.Revision?.Length ?? 0)) * sizeof(char)) + EmbeddingVectorCacheBudget.EntryOverheadBytes,
            timeProvider);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PlaybookActionRecord>> SelectTopKAsync(string query,
        IReadOnlyList<PlaybookActionRecord> candidates,
        int k,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        // Disabled gate: no embedding model configured => the lexical ranker is the effective ranker. No embedding
        // client is constructed and no runtime is touched (the "lexical stays default" / CI behavior).
        var model = _options.EmbeddingModelName;
        if (string.IsNullOrWhiteSpace(model))
        {
            return await _lexical.SelectTopKAsync(query, candidates, k, cancellationToken);
        }

        if (k <= 0 || candidates.Count == 0)
        {
            return [];
        }

        try
        {
            return await RankByEmbeddingAsync(query, candidates, k, model, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Never swallow cancellation — let the send's own cancellation propagate.
            throw;
        }
        catch (OperatorEjectedException)
        {
            // An unattended run's reload of an ejected embedder was vetoed: an expected state, logged once without a stack.
            _logger.LogInformation("Embedding model {EmbeddingModel} is operator-ejected, ranking lexically for this send.", model);
            return await _lexical.SelectTopKAsync(query, candidates, k, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            // Any node-local embedding hiccup degrades to the deterministic lexical ranker: a model not pulled, a
            // server down, a transport error, or an unregistered provider name. None is a reason to break the send.
            return await FallBackToLexicalAsync(query, candidates, k, exception, cancellationToken);
        }
    }

    // The single lexical-fallback site: one text-free Warning, never any playbook or query text, then the lexical
    // ranker. A null exception is the non-exceptional degrade, such as a short response, and still logs at Warning.
    private Task<IReadOnlyList<PlaybookActionRecord>> FallBackToLexicalAsync(string query,
        IReadOnlyList<PlaybookActionRecord> candidates,
        int k,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning(exception,
            "Embedding-based playbook retrieval failed; falling back to lexical ranking for this send.");
        return _lexical.SelectTopKAsync(query, candidates, k, cancellationToken);
    }

    private async Task<IReadOnlyList<PlaybookActionRecord>> RankByEmbeddingAsync(string query,
        IReadOnlyList<PlaybookActionRecord> candidates,
        int k,
        string model,
        CancellationToken cancellationToken)
    {
        // Route by the model's routing id; its runtime stands up an embedding process on first use.
        // An unavailable process or a stale id throws a caught type, so retrieval degrades to lexical.
        var provider = await _providerResolver.ResolveProviderForModelAsync(model, cancellationToken);
        using var generator = provider.CreateEmbeddingGenerator(new LocalModelSelection
        {
            ModelName = model,
            ProviderName = provider.ProviderName,
            ResidencyIntent = UnattendedRunScope.IsActive ? ModelResidencyIntent.Background : ModelResidencyIntent.Interactive
        });

        // The pooling the model's GGUF declares, which with the model name fixes how its vectors are pooled: a same-name
        // file replacement can change it, and a vector cached under the old pooling must not meet a fresh query.
        var listed = (await provider.ListModelsAsync(cancellationToken)).FirstOrDefault(descriptor => string.Equals(descriptor.ModelName, model, StringComparison.OrdinalIgnoreCase));
        var pooling = listed?.PoolingType;
        var revision = listed?.RevisionFingerprint;

        // A model the listing left out, weights with no revision, or a header unread or cut before any pooling key cannot be
        // told from other weights under the same name: that ranking embeds everything and neither reads nor writes the cache.
        var weightsUnknown = listed is null or { HeaderUnread: true } or { HeaderTruncated: true, PoolingType: null } || string.IsNullOrWhiteSpace(revision);
        var keys = new EmbeddingCacheKey[candidates.Count];
        var textByKey = new Dictionary<EmbeddingCacheKey, string>(candidates.Count);
        for (var index = 0; index < candidates.Count; index++)
        {
            var candidate = candidates[index];
            keys[index] = new EmbeddingCacheKey(candidate.Id, candidate.Version, model, pooling, revision);
            textByKey[keys[index]] = CandidateText(candidate);
        }

        // The cache resolves what it can, waiting on a concurrent send already embedding the same candidate, and the
        // remaining misses plus the query go out as ONE batch. The query is always re-embedded and never cached.
        var queryVector = ReadOnlyMemory<float>.Empty;
        var candidateVectors = weightsUnknown
            ? await EmbedMissingCandidatesAsync(keys, cancellationToken)
            : await _cache.GetOrAddManyAsync(keys, EmbedMissingCandidatesAsync, cancellationToken);

        if (candidateVectors is null)
        {
            return await FallBackToLexicalAsync(query, candidates, k, exception: null, cancellationToken);
        }

        return candidates
               .Select((candidate, index) => new ScoredCandidate(candidate, KnowledgeVectorMath.CosineScore(queryVector, candidateVectors[index])))
               .OrderByDescending(scored => scored.Score)
               .ThenBy(scored => scored.Action.Priority)
               .ThenBy(scored => scored.Action.CreatedAtUtc)
               .Take(k)
               .Select(scored => scored.Action)
               .ToList();

        async Task<IReadOnlyList<ReadOnlyMemory<float>>?> EmbedMissingCandidatesAsync(IReadOnlyList<EmbeddingCacheKey> missing,
            CancellationToken token)
        {
            var batchTexts = new List<string>(missing.Count + 1);
            foreach (var key in missing)
            {
                batchTexts.Add(textByKey[key]);
            }

            batchTexts.Add(query);

            var generated = await generator.GenerateAsync(batchTexts, options: null, token);

            // A well-behaved generator returns one embedding per input, in order; a short response would make the
            // positional indexing throw outside the narrow catch, so signal a degrade instead. Nothing is logged.
            if (generated.Count != batchTexts.Count)
            {
                return null;
            }

            queryVector = generated[^1].Vector;
            var vectors = new ReadOnlyMemory<float>[missing.Count];
            for (var position = 0; position < missing.Count; position++)
            {
                vectors[position] = generated[position].Vector;
            }

            return vectors;
        }
    }

    private static string CandidateText(PlaybookActionRecord candidate)
    {
        return candidate.TriggerCondition ?? candidate.Behavior;
    }

    private readonly record struct EmbeddingCacheKey(Guid ActionId, int Version, string Model, long? PoolingType, string? Revision);

    private readonly record struct ScoredCandidate(PlaybookActionRecord Action, float Score);
}
