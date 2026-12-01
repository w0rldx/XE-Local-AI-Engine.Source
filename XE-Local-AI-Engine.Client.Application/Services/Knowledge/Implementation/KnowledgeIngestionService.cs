namespace XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;

using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.LlamaServer;
using static Chat.Implementation.NodeChatPersistenceSql;

/// <summary>
///     Default <see cref="IKnowledgeIngestionService" />: drives one document through the pipeline, advancing
///     <c>knowledge_documents.status</c> at each transition and setting a content-free <c>failure_reason</c> on failure.
/// </summary>
/// <remarks>
///     The final Indexed transition is performed atomically by <see cref="IKnowledgeIndexWriter" />. No chunk or document
///     text ever reaches a log.
/// </remarks>
public sealed class KnowledgeIngestionService : IKnowledgeIngestionService
{
    internal const string ContentMissingReason = "The document content could not be found.";
    internal const string UnsupportedReason = "This file type is not supported for the knowledge base.";
    internal const string ExtractionFailedReason = "The document text could not be extracted.";
    internal const string EmptyDocumentReason = "No extractable text was found in the document.";
    internal const string UnexpectedReason = "Ingestion failed unexpectedly. Retry the upload.";
    internal const string EmbeddingModelChangedReason = "The embedding model changed while the document was being indexed. Retry the document.";
    internal const string TimedOutReason = "The document took too long to process and was stopped.";

    // Stored on a Pending row, not a Failed one: the stranded sweep skips it until the worker's wake clears it.
    internal const string WaitingForEmbeddingModelReason = "Waiting for the embedding model, which was unloaded. Ingestion continues once it is loaded again.";

    /// <summary>How many times a vetoed run tries to hand its row back before leaving it to startup recovery.</summary>
    internal const int MaxVetoReleaseAttempts = 3;

    /// <summary>The pause between two attempts to hand a vetoed run's row back.</summary>
    internal static readonly TimeSpan VetoReleaseRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly NodeChatDbContext _dbContext;
    private readonly IKnowledgeDocumentBlobStore _blobStore;
    private readonly IDocumentTextExtractor _extractor;
    private readonly HeaderBoundaryChunkingService _chunkingService;
    private readonly IKnowledgeChunkEmbedder _embedder;
    private readonly IKnowledgeIndexWriter _indexWriter;
    private readonly IKnowledgeIndexingNotifier _notifier;
    private readonly IKnowledgeChunkEmbeddingCache? _embeddingCache;
    private readonly INodeSettingsStore? _settingsStore;
    private readonly TimeSpan _documentTimeout;
    private readonly int _maxCoalescedRetries;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KnowledgeIngestionService> _logger;

    public KnowledgeIngestionService(NodeChatDbContext dbContext,
        IKnowledgeDocumentBlobStore blobStore,
        IDocumentTextExtractor extractor,
        HeaderBoundaryChunkingService chunkingService,
        IKnowledgeChunkEmbedder embedder,
        IKnowledgeIndexWriter indexWriter,
        IKnowledgeIndexingNotifier notifier,
        TimeProvider timeProvider,
        ILogger<KnowledgeIngestionService> logger,
        IKnowledgeChunkEmbeddingCache? embeddingCache = null,
        IOptions<KnowledgeBaseOptions>? options = null,
        INodeSettingsStore? settingsStore = null)
    {
        _settingsStore = settingsStore;
        var knowledgeOptions = options?.Value ?? new KnowledgeBaseOptions();
        _documentTimeout = TimeSpan.FromMinutes(Math.Max(1, knowledgeOptions.IngestionDocumentTimeoutMinutes));
        _maxCoalescedRetries = Math.Max(1, knowledgeOptions.MaxConcurrentIngestions);
        ArgumentNullException.ThrowIfNull(dbContext);
        _dbContext = dbContext;
        ArgumentNullException.ThrowIfNull(blobStore);
        _blobStore = blobStore;
        ArgumentNullException.ThrowIfNull(extractor);
        _extractor = extractor;
        ArgumentNullException.ThrowIfNull(chunkingService);
        _chunkingService = chunkingService;
        ArgumentNullException.ThrowIfNull(embedder);
        _embedder = embedder;
        ArgumentNullException.ThrowIfNull(indexWriter);
        _indexWriter = indexWriter;
        ArgumentNullException.ThrowIfNull(notifier);
        _notifier = notifier;
        _embeddingCache = embeddingCache;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public async Task<KnowledgeIngestionRunOutcome> RunAsync(Guid documentId, CancellationToken cancellationToken)
    {
        DocumentRevision? revision = null;
        using var budget = new CancellationTokenSource(_documentTimeout, _timeProvider);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            revision = await ReadDocumentRevisionAsync(documentId, run.Token);

            // Every (re)ingest path resets the row to Pending first, so an Indexed row at this point is a duplicate run of
            // the current content: re-running it would only drop it out of search, or flip it to Failed if the run fails.
            if (revision is null || revision.Value.Status == nameof(KnowledgeDocumentStatus.Indexed))
            {
                return KnowledgeIngestionRunOutcome.Completed;
            }

            await IngestAsync(documentId, revision.Value, run.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The worker's own stop: hand the attempt back so a clean shutdown never counts toward the interrupted limit.
            await SafeReleaseAsync(documentId, revision?.ContentHash);
            throw;
        }
        catch (OperationCanceledException exception) when (budget.IsCancellationRequested)
        {
            LogIngestionFailure(documentId, exception);
            await SafeFailAsync(documentId, revision?.ContentHash, TimedOutReason);
        }
        catch (OperatorEjectedException)
        {
            // Not a failure: the embedder waits for a user to load it again, and the worker's wake re-admits the row.
            _logger.LogInformation("Knowledge ingestion of document {DocumentId} waits for the embedding model, which the operator ejected.", documentId);
            return await ReleaseVetoedAsync(documentId, revision?.ContentHash);
        }
        catch (KnowledgeIngestionException exception)
        {
            LogIngestionFailure(documentId, exception);
            await SafeFailAsync(documentId, revision?.ContentHash, exception.Reason);
        }
        catch (Exception exception)
        {
            LogIngestionFailure(documentId, exception);
            await SafeFailAsync(documentId, revision?.ContentHash, UnexpectedReason);
        }

        return KnowledgeIngestionRunOutcome.Completed;
    }

    /// <summary>
    ///     Logs an ingestion failure with the exception TYPE plus the causal chain's messages.
    /// </summary>
    /// <remarks>
    ///     A bare type name leaves the operator without a status, a server response or a failing step, and a TRANSPORT
    ///     failure's message is not document content. The no-content-in-logs rule is preserved by the SOURCES, not by
    ///     suppressing the message: every reason this pipeline raises is a fixed const string (this type's <c>*Reason</c>
    ///     fields and <see cref="KnowledgeChunkEmbedder" />'s), the provider layer sanitizes llama-server's response, and no
    ///     chunk text is interpolated into either. The actionable detail lives in the innermost transport exception.
    /// </remarks>
    private void LogIngestionFailure(Guid documentId, Exception exception)
    {
        var chain = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            chain.Add($"{current.GetType().Name}: {current.Message}");
        }

        _logger.LogWarning("Knowledge ingestion failed for document {DocumentId} ({ErrorClass}): {FailureChain}",
            documentId,
            exception.GetType().Name,
            string.Join(" -> ", chain));
    }

    private async Task IngestAsync(Guid documentId, DocumentRevision revision, CancellationToken cancellationToken)
    {
        if (!await SetStatusAsync(documentId,
                revision.ContentHash,
                KnowledgeDocumentStatus.Extracting,
                failureReason: null,
                cancellationToken))
        {
            return;
        }

        // A row without chunks has nothing searchable to refresh, so it parks before paying for extraction; an indexed
        // row's re-index still extracts and meets the veto at its embed.
        if (revision.ChunkCount == 0 && await _embedder.IsEmbeddingModelEjectedAsync(cancellationToken))
        {
            throw new OperatorEjectedException("The embedding model was ejected by the operator.");
        }

        var bytes = await _blobStore.ReadBytesAsync(documentId, cancellationToken);
        if (bytes is null)
        {
            _ = await SetStatusAsync(documentId,
                revision.ContentHash,
                KnowledgeDocumentStatus.Failed,
                ContentMissingReason,
                cancellationToken);
            return;
        }

        using var stream = new MemoryStream(bytes, writable: false);
        // On the pool and awaited with the token, so a parser that never checks it still frees the slot when the budget fires.
        var extraction = await Task.Run(() => _extractor.ExtractStructuredAsync(stream,
                                           revision.SourcePath ?? documentId.ToString("D"),
                                           revision.Extension,
                                           cancellationToken),
                                       cancellationToken)
                                   .WaitAsync(cancellationToken);
        switch (extraction.Status)
        {
            case DocumentExtractionStatus.Unsupported:
                _ = await SetStatusAsync(documentId,
                    revision.ContentHash,
                    KnowledgeDocumentStatus.Failed,
                    UnsupportedReason,
                    cancellationToken);
                return;
            case DocumentExtractionStatus.Failed:
                // Every extractor Error is content-free by design, so it is persisted and logged as the reason.
                _logger.LogWarning("Knowledge document {DocumentId} failed text extraction: {Reason}", documentId, extraction.Error ?? ExtractionFailedReason);
                _ = await SetStatusAsync(documentId,
                    revision.ContentHash,
                    KnowledgeDocumentStatus.Failed,
                    extraction.Error ?? ExtractionFailedReason,
                    cancellationToken);
                return;
            case DocumentExtractionStatus.Extracted:
            default:
                break;
        }

        if (!await SetStatusAsync(documentId,
                revision.ContentHash,
                KnowledgeDocumentStatus.Chunking,
                failureReason: null,
                cancellationToken))
        {
            return;
        }

        // Token-aware sizing: tighten the chunk budget to the resolved embedding window when discoverable, so a chunk and
        // its heading prefix fit it. Best-effort — a null window keeps MaxChunkTokens; a provider failure surfaces at embed.
        var embeddingContextWindow = await _embedder.ResolveEmbeddingContextWindowAsync(cancellationToken);
        var chunking = _chunkingService.Chunk(extraction.Document!, embeddingContextWindow);
        chunking = ApplySourceMetadata(chunking, revision.Extension, revision.SourcePath);
        if (chunking.Chunks.Count == 0)
        {
            _ = await SetStatusAsync(documentId,
                revision.ContentHash,
                KnowledgeDocumentStatus.Failed,
                EmptyDocumentReason,
                cancellationToken);
            return;
        }

        // Repository updates reuse document_id, so existence alone cannot prove this job still owns the current source.
        if (!await DocumentMatchesRevisionAsync(documentId, revision.ContentHash, cancellationToken))
        {
            return;
        }

        if (!await SetStatusAsync(documentId,
                revision.ContentHash,
                KnowledgeDocumentStatus.Embedding,
                failureReason: null,
                cancellationToken))
        {
            return;
        }

        // Embed the contextual text (heading trail + content) so short chunks under a heading stay retrievable; the stored
        // chunk content remains the plain text.
        var embeddingResult = await EmbedWithReuseAsync(chunking.Chunks, cancellationToken);
        if (embeddingResult.Vectors.Count != chunking.Chunks.Count)
        {
            _ = await SetStatusAsync(documentId,
                revision.ContentHash,
                KnowledgeDocumentStatus.Failed,
                UnexpectedReason,
                cancellationToken);
            return;
        }

        var indexChunks = BuildIndexChunks(chunking.Chunks, embeddingResult.Vectors, embeddingResult.Dimension);

        // Stamp the RESOLVED model that produced the vectors, not the configured name, on the document row and every
        // chunk-vector scope key, so a later same-dimension swap has the catalog flag the document stale for a reindex.
        var input = new KnowledgeIndexInput
        {
            DocumentId = documentId,
            SourceContentHash = revision.ContentHash,
            EmbeddingModel = embeddingResult.ResolvedModel,
            VectorIdentity = embeddingResult.VectorIdentity,
            VectorDimension = embeddingResult.Dimension,
            Sections = chunking.Sections,
            Chunks = indexChunks
        };

        // The writer performs the final Indexed transition atomically; false means the document was deleted or replaced
        // mid-flight, so the stale write was skipped. On success push Indexed: the writer set it in its own transaction.
        var indexed = await _indexWriter.WriteAsync(input, cancellationToken);
        if (indexed)
        {
            _logger.LogInformation("Knowledge document {DocumentId} indexed.", documentId);
            await PinEmbeddingModelIfUnsetAsync(embeddingResult.RoutingModelId, cancellationToken);
            await _notifier.NotifyDocumentChangedAsync(documentId, KnowledgeDocumentStatus.Indexed, cancellationToken);
        }
    }

    // The first committed index pins the model that built it, so a second embedder installed later can never take over
    // silently. Write-once; the document is already Indexed, so a settings-file failure is logged and never fails it.
    private async Task PinEmbeddingModelIfUnsetAsync(string resolvedModel, CancellationToken cancellationToken)
    {
        if (_settingsStore is null || string.IsNullOrWhiteSpace(resolvedModel))
        {
            return;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace((await _settingsStore.LoadAsync(cancellationToken)).KnowledgeEmbeddingModelName))
            {
                return;
            }

            if (await KnowledgeEmbeddingModelPin.PinIfUnsetAsync(_settingsStore, resolvedModel, cancellationToken))
            {
                _logger.LogInformation("Pinned the knowledge embedding model {ModelName} after an index commit.", resolvedModel);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not pin the knowledge embedding model ({ExceptionType}); the next index commit retries.",
                exception.GetType().Name);
        }
    }

    private async Task<KnowledgeEmbeddingResult> EmbedWithReuseAsync(IReadOnlyList<KnowledgeChunk> chunks,
        CancellationToken cancellationToken)
    {
        var contextualTexts = chunks.Select(static chunk => chunk.ContextualContent).ToList();
        if (_embeddingCache is null)
        {
            return await _embedder.EmbedAsync(contextualTexts, cancellationToken);
        }

        var descriptor = await _embedder.ResolveExpectedVectorAsync(cancellationToken);
        if (descriptor is null)
        {
            return await _embedder.EmbedAsync(contextualTexts, cancellationToken);
        }

        var textByKey = new Dictionary<KnowledgeChunkEmbeddingCacheKey, string>();
        var keys = new List<KnowledgeChunkEmbeddingCacheKey>(chunks.Count);
        foreach (var chunk in chunks)
        {
            var key = new KnowledgeChunkEmbeddingCacheKey(chunk.EmbeddingInputHash,
                KnowledgeIndexVersions.Parser,
                KnowledgeIndexVersions.Chunker,
                descriptor.VectorIdentity,
                descriptor.Dimension);
            keys.Add(key);
            textByKey.TryAdd(key, chunk.ContextualContent);
        }

        IReadOnlyList<byte[]> vectors;
        var retries = 0;
        while (true)
        {
            try
            {
                vectors = await _embeddingCache.GetOrCreateManyAsync(keys, EmbedMissingAsync, cancellationToken);
                break;
            }
            catch (InvalidOperationException exception) when (retries < (exception is KnowledgeChunkEmbeddingUnresolvedException ? _maxCoalescedRetries : 1))
            {
                // Another run's shared-chunk embed failed, cause unseen: retry as owner (each round one run meets the real cause,
                // so at most one round per concurrent run). Any other failure gets one retry; a repeat propagates.
                retries++;
            }
        }

        return new KnowledgeEmbeddingResult
        {
            Vectors = vectors,
            ResolvedModel = descriptor.ResolvedModel,
            RoutingModelId = descriptor.RoutingModelId,
            VectorIdentity = descriptor.VectorIdentity,
            Dimension = descriptor.Dimension
        };

        async Task<IReadOnlyList<byte[]>> EmbedMissingAsync(IReadOnlyList<KnowledgeChunkEmbeddingCacheKey> missing, CancellationToken token)
        {
            var texts = missing.Select(key => textByKey[key]).ToList();
            var generated = await _embedder.EmbedAsync(texts, token);
            if (!string.Equals(generated.ResolvedModel, descriptor.ResolvedModel, StringComparison.Ordinal)
                || !string.Equals(generated.VectorIdentity, descriptor.VectorIdentity, StringComparison.Ordinal)
                || generated.Dimension != descriptor.Dimension)
            {
                throw new KnowledgeIngestionException(EmbeddingModelChangedReason);
            }

            return generated.Vectors;
        }
    }

    private static List<KnowledgeIndexChunk> BuildIndexChunks(IReadOnlyList<KnowledgeChunk> chunks, IReadOnlyList<byte[]> embeddings, int dimension)
    {
        var indexChunks = new List<KnowledgeIndexChunk>(chunks.Count);
        for (var index = 0; index < chunks.Count; index++)
        {
            var chunk = chunks[index];
            indexChunks.Add(new KnowledgeIndexChunk
            {
                ChunkIndex = chunk.ChunkIndex,
                SectionOrdinal = chunk.SectionOrdinal,
                Content = chunk.Content,
                HeadingPath = chunk.HeadingPath,
                TokenCount = chunk.TokenCount,
                Embedding = embeddings[index],
                Dim = dimension,
                PageNumber = chunk.PageNumber,
                StartOffset = chunk.StartOffset,
                EndOffset = chunk.EndOffset,
                ContentKind = chunk.ContentKind,
                SourcePath = chunk.SourcePath,
                Language = chunk.Language,
                Symbol = chunk.Symbol,
                ContentHash = chunk.ContentHash,
                EmbeddingInputHash = chunk.EmbeddingInputHash
            });
        }

        return indexChunks;
    }

    private async Task<DocumentRevision?> ReadDocumentRevisionAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var connection = _dbContext.Database.GetDbConnection();
        await OpenIfNeededAsync(connection, cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT extension, source_path, content_hash, status, chunk_count FROM knowledge_documents WHERE document_id = $document_id;";
        AddParameter(command, "$document_id", documentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DocumentRevision(reader.GetString(0),
            await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4));
    }

    private static KnowledgeChunkingResult ApplySourceMetadata(KnowledgeChunkingResult chunking, string extension, string? sourcePath)
    {
        var (contentKind, language) = Classify(extension);
        var enriched = new List<KnowledgeChunk>(chunking.Chunks.Count);
        foreach (var chunk in chunking.Chunks)
        {
            var symbol = contentKind == "code" ? KnowledgeCodeSymbolExtractor.ExtractPrimary(chunk.Content) : null;
            var metadata = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                _ = metadata.Append("Path: ").Append(sourcePath).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(language))
            {
                _ = metadata.Append("Language: ").Append(language).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(symbol))
            {
                _ = metadata.Append("Symbol: ").Append(symbol).Append('\n');
            }

            var contextual = metadata.Length == 0
                ? chunk.ContextualContent
                : string.Concat(metadata.ToString(), "\n", chunk.ContextualContent);
            enriched.Add(chunk with
            {
                ContextualContent = contextual,
                ContentKind = contentKind,
                SourcePath = sourcePath,
                Language = language,
                Symbol = symbol,
                EmbeddingInputHash = Hash(contextual)
            });
        }

        return chunking with
        {
            Chunks = enriched
        };
    }

    private static ContentClassification Classify(string extension)
    {
        return extension.ToUpperInvariant() switch
        {
            ".CS" => new ContentClassification("code", "csharp"),
            ".TS" or ".TSX" => new ContentClassification("code", "typescript"),
            ".JS" or ".JSX" or ".MJS" or ".CJS" => new ContentClassification("code", "javascript"),
            ".PY" => new ContentClassification("code", "python"),
            ".JAVA" => new ContentClassification("code", "java"),
            ".GO" => new ContentClassification("code", "go"),
            ".RS" => new ContentClassification("code", "rust"),
            ".CPP" or ".CC" or ".CXX" or ".HPP" or ".HH" => new ContentClassification("code", "cpp"),
            ".C" or ".H" => new ContentClassification("code", "c"),
            ".FS" or ".FSX" => new ContentClassification("code", "fsharp"),
            ".VB" => new ContentClassification("code", "visual-basic"),
            ".SH" or ".BASH" or ".ZSH" => new ContentClassification("code", "shell"),
            ".PS1" => new ContentClassification("code", "powershell"),
            ".SQL" => new ContentClassification("code", "sql"),
            ".LOG" => new ContentClassification("log", null),
            ".MD" or ".MARKDOWN" or ".HTML" or ".HTM" or ".XAML" => new ContentClassification("markup", null),
            ".JSON" or ".JSONC" or ".XML" or ".YAML" or ".YML" or ".TOML" or ".INI" or ".CFG" or ".CONF" => new ContentClassification("structured", null),
            _ => new ContentClassification("text", null)
        };
    }

    private static string Hash(string content)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
    }

    private async Task<bool> DocumentMatchesRevisionAsync(Guid documentId,
        string contentHash,
        CancellationToken cancellationToken)
    {
        var connection = _dbContext.Database.GetDbConnection();
        await OpenIfNeededAsync(connection, cancellationToken);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM knowledge_documents WHERE document_id = $document_id AND content_hash = $content_hash;";
        AddParameter(command, "$document_id", documentId);
        AddParameter(command, "$content_hash", contentHash);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is not null and not DBNull;
    }

    private async Task<bool> SetStatusAsync(Guid documentId,
        string contentHash,
        KnowledgeDocumentStatus status,
        string? failureReason,
        CancellationToken cancellationToken)
    {
        var connection = _dbContext.Database.GetDbConnection();
        await OpenIfNeededAsync(connection, cancellationToken);

        // The move to Extracting is the real start of a run, so it is what counts an attempt for startup recovery.
        await using var command = connection.CreateCommand();
        command.CommandText = """
                              UPDATE knowledge_documents
                              SET status = $status, failure_reason = $failure_reason, updated_at_utc = $updated_at_utc,
                                  ingestion_attempts = ingestion_attempts + $attempt
                              WHERE document_id = $document_id
                                AND content_hash = $content_hash;
                              """;
        AddParameter(command, "$status", status.ToString());
        AddParameter(command, "$attempt", status == KnowledgeDocumentStatus.Extracting ? 1 : 0);
        AddParameter(command, "$failure_reason", failureReason);
        AddParameter(command, "$updated_at_utc", _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        AddParameter(command, "$document_id", documentId);
        AddParameter(command, "$content_hash", contentHash);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (!changed)
        {
            return false;
        }

        // Push every non-terminal transition and any Failed transition (the Indexed transition is pushed by the caller,
        // since the index writer sets it inside its own transaction). Best-effort — the notifier never throws.
        await _notifier.NotifyDocumentChangedAsync(documentId, status, cancellationToken);
        return true;
    }

    // Failure-path status write on a fresh token so a status update is never lost to the original cancellation.
    private async Task SafeFailAsync(Guid documentId, string? contentHash, string reason)
    {
        if (contentHash is null)
        {
            return;
        }

        try
        {
            _ = await SetStatusAsync(documentId,
                contentHash,
                KnowledgeDocumentStatus.Failed,
                reason,
                CancellationToken.None);
        }
        catch (DbException exception)
        {
            // The document may have been deleted, or the database may be unavailable; the failure reason is best-effort.
            _logger.LogWarning("Could not persist the Failed status for document {DocumentId} ({ErrorClass}).", documentId, exception.GetType().Name);
        }
    }

    /// <summary>
    ///     Returns a run stopped by the worker's own shutdown to Pending and takes back the attempt its start counted.
    /// </summary>
    /// <remarks>
    ///     Only a row still mid-pipeline is touched: a run cancelled before it reached Extracting counted nothing. Runs
    ///     on a fresh token because the caller's is already cancelled; best-effort like <see cref="SafeFailAsync" />.
    /// </remarks>
    private async Task SafeReleaseAsync(Guid documentId, string? contentHash)
    {
        if (contentHash is null)
        {
            return;
        }

        try
        {
            var connection = _dbContext.Database.GetDbConnection();
            await OpenIfNeededAsync(connection, CancellationToken.None);

            await using var command = connection.CreateCommand();
            command.CommandText = """
                                  UPDATE knowledge_documents
                                  SET status = $pending, updated_at_utc = $updated_at_utc,
                                      ingestion_attempts = MAX(ingestion_attempts - 1, 0)
                                  WHERE document_id = $document_id
                                    AND content_hash = $content_hash
                                    AND status IN ($extracting, $chunking, $embedding);
                                  """;
            AddParameter(command, "$pending", nameof(KnowledgeDocumentStatus.Pending));
            AddParameter(command, "$updated_at_utc", _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            AddParameter(command, "$document_id", documentId);
            AddParameter(command, "$content_hash", contentHash);
            AddParameter(command, "$extracting", nameof(KnowledgeDocumentStatus.Extracting));
            AddParameter(command, "$chunking", nameof(KnowledgeDocumentStatus.Chunking));
            AddParameter(command, "$embedding", nameof(KnowledgeDocumentStatus.Embedding));
            _ = await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is DbException or InvalidOperationException)
        {
            // Never replaces the caller's cancellation. The row then keeps its counted attempt; startup recovery bounds it.
            _logger.LogWarning("Could not release the interrupted run of document {DocumentId} ({ErrorClass}).", documentId, exception.GetType().Name);
        }
    }

    /// <summary>
    ///     Hands a run the operator's embedder eject vetoed back to Pending with <see cref="WaitingForEmbeddingModelReason" />,
    ///     and refunds the attempt its start counted.
    /// </summary>
    /// <remarks>
    ///     One UPDATE guarded on this run's content hash and an in-progress status, so a row deleted, replaced or reset
    ///     meanwhile is left alone. A write that keeps failing leaves the row in progress for startup recovery (or a
    ///     reindex); it is never marked Failed, because nothing failed.
    /// </remarks>
    private async Task<KnowledgeIngestionRunOutcome> ReleaseVetoedAsync(Guid documentId, string? contentHash)
    {
        if (contentHash is null)
        {
            return KnowledgeIngestionRunOutcome.Completed;
        }

        bool released;
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                released = await TryReleaseVetoedAsync(documentId, contentHash);
                break;
            }
            catch (Exception exception) when (exception is DbException or InvalidOperationException)
            {
                if (attempt >= MaxVetoReleaseAttempts)
                {
                    _logger.LogError("Could not hand document {DocumentId} back to wait for the embedding model ({ErrorClass}); it stays in progress until the next start or a reindex.",
                        documentId,
                        exception.GetType().Name);
                    return KnowledgeIngestionRunOutcome.Completed;
                }
            }

            await Task.Delay(VetoReleaseRetryDelay, _timeProvider, CancellationToken.None);
        }

        if (!released)
        {
            return KnowledgeIngestionRunOutcome.Completed;
        }

        await _notifier.NotifyDocumentChangedAsync(documentId, KnowledgeDocumentStatus.Pending, CancellationToken.None);
        return KnowledgeIngestionRunOutcome.Deferred;
    }

    private async Task<bool> TryReleaseVetoedAsync(Guid documentId, string contentHash)
    {
        var connection = _dbContext.Database.GetDbConnection();
        await OpenIfNeededAsync(connection, CancellationToken.None);

        await using var command = connection.CreateCommand();
        command.CommandText = """
                              UPDATE knowledge_documents
                              SET status = $pending, failure_reason = $reason, updated_at_utc = $updated_at_utc,
                                  ingestion_attempts = MAX(ingestion_attempts - 1, 0)
                              WHERE document_id = $document_id
                                AND content_hash = $content_hash
                                AND status IN ($extracting, $chunking, $embedding);
                              """;
        AddParameter(command, "$pending", nameof(KnowledgeDocumentStatus.Pending));
        AddParameter(command, "$reason", WaitingForEmbeddingModelReason);
        AddParameter(command, "$updated_at_utc", _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        AddParameter(command, "$document_id", documentId);
        AddParameter(command, "$content_hash", contentHash);
        AddParameter(command, "$extracting", nameof(KnowledgeDocumentStatus.Extracting));
        AddParameter(command, "$chunking", nameof(KnowledgeDocumentStatus.Chunking));
        AddParameter(command, "$embedding", nameof(KnowledgeDocumentStatus.Embedding));
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }

    private readonly record struct DocumentRevision(string Extension, string? SourcePath, string ContentHash, string Status, long ChunkCount);

    // How a chunk's source file is labeled for retrieval: the coarse kind ("code", "log", "markup", "structured",
    // "text") plus the concrete language when the extension names one.
    private readonly record struct ContentClassification(string ContentKind, string? Language);
}
