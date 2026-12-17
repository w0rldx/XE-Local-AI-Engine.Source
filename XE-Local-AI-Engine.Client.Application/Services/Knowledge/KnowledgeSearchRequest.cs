namespace XE_Local_AI_Engine.Client.Services.Knowledge;

/// <summary>
///     A hybrid knowledge-base search request.
/// </summary>
public sealed class KnowledgeSearchRequest
{
    // Workspace sources must never send a query to an embedding or reranking provider.
    internal bool LexicalOnly { get; init; }

    /// <summary>The untrusted user query. Escaped before it reaches FTS and embedded for the vector arm.</summary>
    public required string Query { get; init; }

    /// <summary>Maximum number of fused results to return.</summary>
    public required int Limit { get; init; }

    /// <summary>Optional scope: restrict the search to a single document.</summary>
    public Guid? DocumentId { get; init; }

    /// <summary>When true, each hit's content is expanded with its surrounding neighbor chunks.</summary>
    public bool ExpandNeighbors { get; init; }

    /// <summary>Collection/project namespace. Defaults to the backwards-compatible node corpus.</summary>
    public string CollectionId { get; init; } = KnowledgeCollectionScope.DefaultId;

    /// <summary>When true, <see cref="CollectionId" /> is ignored and every collection is searched.</summary>
    /// <remarks>
    ///     A separate flag rather than a collection value, so no client-supplied id can ever widen a search: only the
    ///     plain-chat grounding of an "All collections" turn and an unpinned agent search that names no collection set it.
    /// </remarks>
    public bool AllCollections { get; init; }

    /// <summary>When true, each hit carries its document's decrypted display name in <see cref="KnowledgeSearchHit.DocumentName" />.</summary>
    /// <remarks>
    ///     Set only by the model-facing callers (plain-chat grounding, the agent search tool), so the model cites a name
    ///     the operator recognises. The REST search never sets it, so its response still carries no file name.
    /// </remarks>
    public bool IncludeDocumentNames { get; init; }
}

/// <summary>The structured result of a hybrid knowledge-base search.</summary>
public sealed class KnowledgeSearchResult
{
    /// <summary>The fused, hydrated hits ordered by descending fused score.</summary>
    public required IReadOnlyList<KnowledgeSearchHit> Results { get; init; }

    /// <summary>Every degradation this search ran under; empty when the whole pipeline ran.</summary>
    public IReadOnlyList<KnowledgeSearchDegradation> Degradations { get; init; } = [];

    /// <summary>
    ///     Whether the reranked top hit scored below <see cref="KnowledgeBaseOptions.WeakMatchRerankScoreThreshold" />:
    ///     the documents hold no strong match for the query.
    /// </summary>
    /// <remarks>
    ///     <see langword="null" /> means no verdict: no hits, or the top hit is not reranked (reranker off, adaptive skip,
    ///     cold, failed or past the budget). A fusion score never reads as strong or weak.
    /// </remarks>
    public bool? WeakMatch { get; init; }
}

/// <summary>
///     One hydrated search hit. <see cref="Title" /> and <see cref="Section" /> are derived from the non-sensitive
///     <c>heading_path</c>/<c>storage_path</c> so a result never exposes the encrypted original file name.
/// </summary>
public sealed class KnowledgeSearchHit
{
    /// <summary>Owning document identifier.</summary>
    public required Guid DocumentId { get; init; }

    /// <summary>Matched chunk identifier.</summary>
    public required Guid ChunkId { get; init; }

    /// <summary>Non-sensitive display title (root heading segment, else the server-generated storage reference).</summary>
    public required string Title { get; init; }

    /// <summary>The document's decrypted display name; <see langword="null" /> unless the request set <see cref="KnowledgeSearchRequest.IncludeDocumentNames" />.</summary>
    public string? DocumentName { get; init; }

    /// <summary>The chunk's heading trail (<c>heading_path</c>), or <see langword="null" /> when there is none.</summary>
    public required string? Section { get; init; }

    /// <summary>The matched chunk content, optionally joined with neighbor chunks when expansion was requested.</summary>
    public required string Content { get; init; }

    /// <summary>Constant provenance tag for this retrieval surface.</summary>
    public required string Source { get; init; }

    /// <summary>Relevance score, higher is more relevant, on the scale <see cref="ScoreKind" /> names. Not a probability; only comparable within one result.</summary>
    /// <remarks>
    ///     <see cref="KnowledgeScoreKind.Fusion" />: the fused Reciprocal Rank Fusion score, roughly 0.01 to 0.06.
    ///     <see cref="KnowledgeScoreKind.Rerank" />: the raw cross-encoder relevance, unbounded and model-specific (bge
    ///     roughly -11 to +7, qwen3 0 to 1).
    /// </remarks>
    public required double Score { get; init; }

    /// <summary>Which scale <see cref="Score" /> is on; every hit of one result shares it.</summary>
    public KnowledgeScoreKind ScoreKind { get; init; }

    /// <summary>Global order of the matched chunk within the document.</summary>
    public required int ChunkIndex { get; init; }

    /// <summary>The owning document's current catalog and pipeline status at retrieval time.</summary>
    /// <remarks>
    ///     A hit only ever exists because the document has queryable chunks, so a status other than
    ///     <see cref="KnowledgeDocumentStatus.Indexed" /> means those chunks are the last successfully-indexed projection
    ///     while a re-index is pending, running or failed.
    /// </remarks>
    public required KnowledgeDocumentStatus DocumentStatus { get; init; }

    /// <summary>
    ///     True when the content is a last-known-good projection, served while the document is mid-reindex or its latest
    ///     re-ingest failed.
    /// </summary>
    /// <remarks>
    ///     Set whenever <see cref="DocumentStatus" /> is not <see cref="KnowledgeDocumentStatus.Indexed" />. Every
    ///     retrieval surface — agent tool output, REST and citation payloads, the UI — discloses it, so a consumer never
    ///     treats potentially-stale content as freshly indexed.
    /// </remarks>
    public required bool ServingLastKnownGood { get; init; }

    public string CollectionId { get; init; } = KnowledgeCollectionScope.DefaultId;

    public string? SourcePath { get; init; }

    public string ContentKind { get; init; } = "text";

    public string? Language { get; init; }

    public string? Symbol { get; init; }

    public int? PageNumber { get; init; }

    public int StartOffset { get; init; }

    public int EndOffset { get; init; }
}
