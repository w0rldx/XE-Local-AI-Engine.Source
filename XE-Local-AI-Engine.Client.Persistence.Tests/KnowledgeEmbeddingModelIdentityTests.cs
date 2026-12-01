namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DataIngestion;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     The RESOLVED embedding model name (from <see cref="IEmbeddingModelResolver" />) — not the configured name — is the
///     single identity used as the stamped <c>embedding_model</c>, the chunk-vector scope key, the search vector filter,
///     and the staleness comparison. These tests drive the real ingestion writer, catalog service, and search service
///     against a provider whose installed set makes the resolver pick a GGUF name that differs from the configured name,
///     so a same-dimension model swap is detectable (the reviewer's latent silent-corruption gap).
/// </summary>
[Category(TestCategories.Integration)]
public sealed class KnowledgeEmbeddingModelIdentityTests : IDisposable
{
    private const string ConfiguredName = "nomic-embed-text";
    private const string ResolvedGgufName = "nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M";

    private const string ResolvedRevisionFingerprint =
        "inventory-v1:b50b9fd9ef78aa8769635ac7b6324c438a2d9c3cb827854dd1383a282fbdf6a1";

    private const string ResolvedVectorIdentity =
        "nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M@inventory-v1:b50b9fd9ef78aa8769635ac7b6324c438a2d9c3cb827854dd1383a282fbdf6a1::layernorm-population-eps1e-5-truncate-l2:v1:512";

    private const string ResolvedNativeIdentity =
        "nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M@inventory-v1:b50b9fd9ef78aa8769635ac7b6324c438a2d9c3cb827854dd1383a282fbdf6a1::native:v1:768";

    private const string BgeNativeIdentity =
        "bge-m3@inventory-v1:26e50285285b6c8f2a6d22cc6a650c14303f9c7b74bfcbd19aa0a111a48d7faa::prompt-none+pool-cls:v1+native:v1:768";

    // Sorts before the nomic GGUF, so it wins the no-pin fallback once installed beside it.
    private const string SecondEmbedderName = "ggml-org/embeddinggemma-2-GGUF:BF16";

    // The EmbeddingGemma profile's identity tag; a corpus indexed before profiles existed carries none.
    private const string GemmaIdentityTag = "prompt-embeddinggemma+pool-mean:v1";

    private const int Dimensions = 768;

    private readonly INodeSqliteKeyHolder _keyHolder = new NullNodeSqliteKeyHolder();
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }

        _keyHolder.Dispose();
    }

    [Test]
    public async Task RunAsync_StampsResolvedModelOnDocumentRowAndEveryChunkVector()
    {
        var databasePath = GetDatabasePath("ingestion-stamp.sqlite");
        var documentId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ConfiguredName, KnowledgeDocumentStatus.Pending);

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            var service = CreateIngestionService(context);
            await service.RunAsync(documentId, CancellationToken.None);
        }

        var stampedDocumentModel = await ReadDocumentModelAsync(databasePath, documentId);
        var vectorModels = await ReadVectorModelsAsync(databasePath, documentId);
        var documentIdentity = await ReadDocumentVectorIdentityAsync(databasePath, documentId);
        var vectorIdentities = await ReadVectorIdentitiesAsync(databasePath, documentId);

        AssertEx.Equal(ResolvedGgufName, stampedDocumentModel);
        AssertEx.True(vectorModels.Count > 0, "Ingestion should have written at least one chunk vector.");
        AssertEx.True(vectorModels.All(model => string.Equals(model, ResolvedGgufName, StringComparison.Ordinal)),
            "Every chunk vector must be keyed by the resolved model name, not the configured name.");
        AssertEx.Equal((ResolvedVectorIdentity, 512), documentIdentity);
        AssertEx.True(vectorIdentities.All(identity => identity == (ResolvedVectorIdentity, 512)),
            "Every vector row must carry the exact canonical transform identity and defensive width.");
    }

    [Test]
    public async Task ListAsync_FlagsStaleOnlyWhenStoredModelDiffersFromResolved()
    {
        var databasePath = GetDatabasePath("catalog-stale.sqlite");
        var freshId = Guid.NewGuid();
        var staleId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        // freshId was embedded by the model the resolver picks now (resolved GGUF) → not stale.
        // staleId still carries the old configured name → stale under the new resolved identity.
        // pendingId is not yet indexed and holds only the upload placeholder (configured name) → never stale.
        await SeedDocumentAsync(databasePath, freshId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedDocumentAsync(databasePath, staleId, ConfiguredName, KnowledgeDocumentStatus.Indexed);
        await SeedDocumentAsync(databasePath, pendingId, ConfiguredName, KnowledgeDocumentStatus.Pending);

        IReadOnlyList<KnowledgeDocumentSummary> documents;
        await using (var context = AgentDefinitionTestContextFactory.Create(databasePath, _keyHolder))
        {
            documents = await CreateCatalogService(context).ListAsync(CancellationToken.None);
        }

        var fresh = documents.Single(document => document.DocumentId == freshId);
        var stale = documents.Single(document => document.DocumentId == staleId);
        var pending = documents.Single(document => document.DocumentId == pendingId);
        AssertEx.False(fresh.StaleModel, "A document embedded by the current resolved model must not be flagged stale.");
        AssertEx.True(stale.StaleModel, "A document embedded by a different model than the current resolved one must be flagged stale.");
        AssertEx.False(pending.StaleModel, "A not-yet-indexed document holding only the upload placeholder must never be flagged stale.");
    }

    /// <summary>
    ///     The management list is paged: no page exceeds its limit, the pages reach every document once, and the total
    ///     and both flags describe the whole filtered set, not the page.
    /// </summary>
    /// <remarks>Every row shares one creation time on purpose: without a tiebreak the offset pages would overlap.</remarks>
    [Test]
    public async Task ListWithEmbeddingStatusAsync_PagesReachEveryDocumentAndFlagsDescribeTheWholeSet()
    {
        var databasePath = GetDatabasePath("catalog-paged.sqlite");
        var staleId = Guid.NewGuid();
        Guid[] pendingIds = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, staleId, ConfiguredName, KnowledgeDocumentStatus.Indexed);
        foreach (var pendingId in pendingIds)
        {
            await SeedDocumentAsync(databasePath, pendingId, ConfiguredName, KnowledgeDocumentStatus.Pending);
        }

        var pages = new List<KnowledgeDocumentListing>();
        KnowledgeDocumentListing byId;
        await using (var context = AgentDefinitionTestContextFactory.Create(databasePath, _keyHolder))
        {
            var catalog = CreateCatalogService(context);
            for (var offset = 0; offset < 5; offset += 2)
            {
                pages.Add(await catalog.ListWithEmbeddingStatusAsync(new KnowledgeDocumentListQuery
                    {
                        Limit = 2,
                        Offset = offset
                    },
                    CancellationToken.None));
            }

            byId = await catalog.ListWithEmbeddingStatusAsync(new KnowledgeDocumentListQuery
                {
                    DocumentIds = [pendingIds[0], pendingIds[2]],
                    Limit = 50
                },
                CancellationToken.None);
        }

        AssertEx.True(pages.All(static page => page.Items.Count <= 2), "no page exceeds its limit.");
        var listed = pages.SelectMany(static page => page.Items).Select(static document => document.DocumentId).ToList();
        AssertEx.Equal(expected: 5, listed.Distinct().Count(), "the pages reach every document exactly once.");
        AssertEx.True(pages.All(static page => page.TotalCount == 5), "the total counts the whole set on every page.");
        AssertEx.True(pages.All(static page => page.HasStaleDocuments), "the stale document is reported from pages it is not on.");
        AssertEx.True(pages.All(static page => page.HasSearchableDocuments), "the indexed document is searchable from pages it is not on.");
        AssertEx.True(byId.Items.Select(static document => document.DocumentId).Order().SequenceEqual(new[]
            {
                pendingIds[0],
                pendingIds[2]
            }.Order()),
            "a by-id read returns exactly the named documents.");
        AssertEx.False(byId.HasSearchableDocuments, "the flags follow the filter: two pending documents hold nothing to search.");
    }

    [Test]
    public async Task ResetStaleDocumentsToPendingAsync_SelectsOnlyDocumentsWhoseStoredModelDiffersFromResolved()
    {
        var databasePath = GetDatabasePath("catalog-reset.sqlite");
        var freshId = Guid.NewGuid();
        var staleId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, freshId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedDocumentAsync(databasePath, staleId, ConfiguredName, KnowledgeDocumentStatus.Indexed);
        // Not-yet-indexed doc carrying the upload placeholder — must NOT be reset even though its stored name differs.
        await SeedDocumentAsync(databasePath, pendingId, ConfiguredName, KnowledgeDocumentStatus.Pending);

        IReadOnlyList<Guid> reset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            reset = await CreateCatalogService(context).ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        AssertEx.Equal(1, reset.Count);
        AssertEx.Equal(staleId, reset[0]);
        AssertEx.Equal(KnowledgeDocumentStatus.Pending.ToString(), await ReadStatusAsync(databasePath, staleId));
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(databasePath, freshId));
    }

    /// <summary>
    ///     Un-normalized vectors sit in the state the AddKnowledgeVectorIdentity migration left (legacy identity, width 0);
    ///     that state alone must show the document stale and queue it for reindex.
    /// </summary>
    [Test]
    public async Task ADocumentAtTheVectorIdentityMigrationState_IsFlaggedStaleAndQueuedForReindex()
    {
        var databasePath = GetDatabasePath("catalog-unnormalized-legacy.sqlite");
        var legacyId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, legacyId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE knowledge_documents SET vector_identity = $identity, vector_dim = 0 WHERE document_id = $id;";
            command.Parameters.AddWithValue("$identity", KnowledgeEmbeddingVectorPolicy.LegacyIdentity);
            command.Parameters.AddWithValue("$id", legacyId);
            _ = await command.ExecuteNonQueryAsync();
        }

        IReadOnlyList<KnowledgeDocumentSummary> documents;
        IReadOnlyList<Guid> reset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            var catalog = CreateCatalogService(context);
            documents = await catalog.ListAsync(CancellationToken.None);
            reset = await catalog.ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        AssertEx.True(documents.Single(document => document.DocumentId == legacyId).StaleModel, "The operator must see the document as stale.");
        AssertEx.Equal(legacyId, reset.Single());
        AssertEx.Equal(KnowledgeDocumentStatus.Pending.ToString(), await ReadStatusAsync(databasePath, legacyId));
    }

    [Test]
    public async Task ResetStaleDocumentsToPendingAsync_ResetsLegacyParserAndChunkerDuringProviderOutage()
    {
        var databasePath = GetDatabasePath("catalog-structure-version-reset.sqlite");
        var legacyId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, legacyId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SetIndexVersionsAsync(databasePath, legacyId, "legacy", "legacy");

        IReadOnlyList<Guid> reset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            var options = Options.Create(new KnowledgeBaseOptions());
            var catalog = new KnowledgeDocumentCatalogService(context,
                CreateOutageProviderResolver(),
                new EmbeddingModelResolver(options, new FakeNodeSettingsStore(new StoredNodeSettings())),
                options,
                TimeProvider.System);
            reset = await catalog.ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        AssertEx.Equal(1, reset.Count);
        AssertEx.Equal(legacyId, reset[0]);
        AssertEx.Equal(KnowledgeDocumentStatus.Pending.ToString(), await ReadStatusAsync(databasePath, legacyId));
    }

    // structured-v2 stored namespaces as code symbols; the v3 bump is what re-queues those documents for re-ingestion.
    [Test]
    public async Task ResetStaleDocumentsToPendingAsync_ResetsStructuredV2ParserOnly()
    {
        var databasePath = GetDatabasePath("catalog-parser-v2-reset.sqlite");
        var staleId = Guid.NewGuid();
        var currentId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, staleId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedDocumentAsync(databasePath, currentId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SetIndexVersionsAsync(databasePath, staleId, "structured-v2", KnowledgeIndexVersions.Chunker);

        IReadOnlyList<Guid> reset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            var options = Options.Create(new KnowledgeBaseOptions());
            var catalog = new KnowledgeDocumentCatalogService(context,
                CreateOutageProviderResolver(),
                new EmbeddingModelResolver(options, new FakeNodeSettingsStore(new StoredNodeSettings())),
                options,
                TimeProvider.System);
            reset = await catalog.ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        AssertEx.Equal(1, reset.Count);
        AssertEx.Equal(staleId, reset[0]);
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(databasePath, currentId));
    }

    [Test]
    public async Task ListAsync_WhenPolicySwitchesToNative_FlagsTheMatryoshkaIndexStale()
    {
        var databasePath = GetDatabasePath("catalog-policy-rollback.sqlite");
        var documentId = Guid.NewGuid();
        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);

        IReadOnlyList<KnowledgeDocumentSummary> documents;
        await using (var context = AgentDefinitionTestContextFactory.Create(databasePath, _keyHolder))
        {
            documents = await CreateCatalogService(context, KnowledgeEmbeddingVectorMode.Native)
                .ListAsync(CancellationToken.None);
        }

        AssertEx.True(documents.Single().StaleModel,
            "Switching to native mode must make a 512-wide Matryoshka identity stale until a full reindex completes.");
    }

    [Test]
    public async Task SearchAsync_FiltersVectorArmByResolvedModelName()
    {
        var databasePath = GetDatabasePath("search-filter.sqlite");

        var vectorSearch = Substitute.For<IVectorSearch>();
        string? capturedModel = null;
        string? capturedIdentity = null;
        var capturedDimension = 0;
        vectorSearch.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Do<string>(model => capturedModel = model),
                        Arg.Do<string>(identity => capturedIdentity = identity),
                        Arg.Do<int>(dimension => capturedDimension = dimension),
                        Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<VectorSearchHit>>([]));

        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context, vectorSearch);

        _ = await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "a query",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(ResolvedGgufName, capturedModel);
        AssertEx.Equal(ResolvedVectorIdentity, capturedIdentity);
        AssertEx.Equal(512, capturedDimension);
    }

    [Test]
    public async Task SearchAsync_WhenIndexedDocumentUsesLegacyVectorIdentity_DisclosesLastKnownGood()
    {
        var databasePath = GetDatabasePath("search-legacy-identity-disclosure.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ConfiguredName, KnowledgeDocumentStatus.Indexed);
        await SeedChunkAsync(databasePath, documentId, chunkId, "legacy lexical content");

        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            EmptyVectorSearch(),
            ftsHits:
            [
                new FtsSearchHit
                {
                    ChunkId = chunkId,
                    DocumentId = documentId,
                    Bm25Score = -1.0
                }
            ]);

        var result = await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "legacy lexical content",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, result.Results.Count);
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed, result.Results[0].DocumentStatus);
        AssertEx.True(result.Results[0].ServingLastKnownGood,
            "An Indexed document whose vectors do not match the current embedding identity must disclose lexical results as last-known-good until reindex.");
        AssertEx.Equal(nameof(KnowledgeSearchDegradation.EmbedderChanged), string.Join(",", result.Degradations),
            "The identity mismatch is promoted once to the response, not left on the hit alone.");
    }

    [Test]
    public async Task SearchAsync_WhenIndexedDocumentMatchesTheQueryIdentity_ReportsNoEmbedderChange()
    {
        var databasePath = GetDatabasePath("search-current-identity.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedChunkAsync(databasePath, documentId, chunkId, "current lexical content");

        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            EmptyVectorSearch(),
            ftsHits:
            [
                new FtsSearchHit
                {
                    ChunkId = chunkId,
                    DocumentId = documentId,
                    Bm25Score = -1.0
                }
            ]);

        var result = await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "current lexical content",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, result.Results.Count);
        AssertEx.False(result.Results[0].ServingLastKnownGood);
        AssertEx.Empty(result.Degradations);
    }

    [Test]
    public async Task SearchAsync_WhenPinnedEmbedderIsMissing_ReportsEmbedderChangedAndNeverEmbedsWithAnotherModel()
    {
        var databasePath = GetDatabasePath("search-pin-missing.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedChunkAsync(databasePath, documentId, chunkId, "current lexical content");

        // The pinned GGUF is gone; another embedder is installed and would win the no-pin fallback.
        var provider = new FixedEmbeddingProvider(Descriptor(SecondEmbedderName));
        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            EmptyVectorSearch(),
            CreateProviderResolver(provider),
            ftsHits:
            [
                new FtsSearchHit
                {
                    ChunkId = chunkId,
                    DocumentId = documentId,
                    Bm25Score = -1.0
                }
            ],
            settingsStore: PinnedStore(ResolvedGgufName));

        var result = await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "current lexical content",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, result.Results.Count);
        AssertEx.Equal("LexicalOnly,EmbedderChanged", string.Join(",", result.Degradations));
        AssertEx.Equal(0, provider.GenerateCallCount, "A missing pin must never embed the query with another installed model.");
    }

    /// <summary>
    ///     A retained bare pin whose GGUF and vectors are still present is a stale id to re-select, not a changed or missing embedder:
    ///     search reports EmbedderStale alone, so the page asks for a re-select rather than a reindex.
    /// </summary>
    [Test]
    public async Task SearchAsync_WhenThePinIsARetainedBareKey_ReportsEmbedderStale_NotEmbedderChanged()
    {
        var databasePath = GetDatabasePath("search-pin-stale.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedChunkAsync(databasePath, documentId, chunkId, "current lexical content");

        var provider = new FixedEmbeddingProvider(Descriptor(ResolvedGgufName));
        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            EmptyVectorSearch(),
            CreateProviderResolver(provider),
            ftsHits:
            [
                new FtsSearchHit
                {
                    ChunkId = chunkId,
                    DocumentId = documentId,
                    Bm25Score = -1.0
                }
            ],
            settingsStore: new FakeNodeSettingsStore(new StoredNodeSettings
            {
                KnowledgeEmbeddingModelName = ResolvedGgufName
            }));

        var result = await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "current lexical content",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, result.Results.Count);
        AssertEx.Equal("LexicalOnly,EmbedderStale", string.Join(",", result.Degradations));
        AssertEx.Equal(0, provider.GenerateCallCount, "A stale pin must never embed the query.");
    }

    [Test]
    public async Task ResetStale_WithAPin_InstallingASecondEmbedderLeavesTheCorpusFresh()
    {
        // Without a pin, the second embedder sorts first and the whole corpus turns stale and re-embeds with it.
        var databasePath = GetDatabasePath("catalog-pin-second-embedder.sqlite");
        var indexedId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, indexedId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        var providerResolver = CreateProviderResolver(new FixedEmbeddingProvider(Descriptor(SecondEmbedderName), Descriptor(ResolvedGgufName)));
        var options = Options.Create(new KnowledgeBaseOptions());

        IReadOnlyList<Guid> pinnedReset;
        IReadOnlyList<Guid> unpinnedReset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            pinnedReset = await new KnowledgeDocumentCatalogService(context, providerResolver,
                    new EmbeddingModelResolver(options, PinnedStore(ResolvedGgufName)), options, TimeProvider.System)
                .ResetStaleDocumentsToPendingAsync(CancellationToken.None);
            unpinnedReset = await new KnowledgeDocumentCatalogService(context, providerResolver,
                    new EmbeddingModelResolver(options, new FakeNodeSettingsStore(new StoredNodeSettings())), options, TimeProvider.System)
                .ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        AssertEx.Empty(pinnedReset, "The pinned model is still installed, so nothing is stale.");
        AssertEx.Equal(indexedId, unpinnedReset.Single(), "Control: the unpinned fallback switches to the second embedder.");
    }

    [Test]
    public async Task RunAsync_PinsTheResolvedModelOnceAfterTheFirstIndexCommit()
    {
        var databasePath = GetDatabasePath("ingestion-pin-once.sqlite");
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, firstId, ConfiguredName, KnowledgeDocumentStatus.Pending);
        await SeedDocumentAsync(databasePath, secondId, ConfiguredName, KnowledgeDocumentStatus.Pending);
        var store = new FakeNodeSettingsStore(new StoredNodeSettings());

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            await CreateIngestionService(context, store).RunAsync(firstId, CancellationToken.None);
        }

        AssertEx.Equal(RoutingId(ResolvedGgufName), store.Current.KnowledgeEmbeddingModelName);
        AssertEx.Equal(1, store.WriteCount);

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            await CreateIngestionService(context, store).RunAsync(secondId, CancellationToken.None);
        }

        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(databasePath, secondId));
        AssertEx.Equal(1, store.WriteCount, "The pin is write-once: a later index commit never rewrites it.");
    }

    [Test]
    public async Task RunAsync_AfterTheAutoPin_TheNextDocumentStillEmbedsWithThePinnedModel()
    {
        // The resolver reads the store the first commit pins into, so a pin it could not route would fail the second run.
        var databasePath = GetDatabasePath("ingestion-pin-read-back.sqlite");
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, firstId, ConfiguredName, KnowledgeDocumentStatus.Pending);
        await SeedDocumentAsync(databasePath, secondId, ConfiguredName, KnowledgeDocumentStatus.Pending);
        var store = new FakeNodeSettingsStore(new StoredNodeSettings());

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            await CreateIngestionService(context, store, resolverStore: store).RunAsync(firstId, CancellationToken.None);
        }

        var pinned = await new EmbeddingModelResolver(Options.Create(new KnowledgeBaseOptions()), store)
            .ResolveAsync(new FixedEmbeddingProvider(Descriptor(ResolvedGgufName)), CancellationToken.None);
        AssertEx.False(pinned.PinnedModelStale, "The node's own pin must be a routing id the resolver can route.");
        AssertEx.True(pinned.IsConfident);

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            await CreateIngestionService(context, store, resolverStore: store).RunAsync(secondId, CancellationToken.None);
        }

        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(databasePath, secondId));
        AssertEx.Equal(ResolvedGgufName, await ReadDocumentModelAsync(databasePath, secondId), "The document stamp stays the artifact key.");
    }

    [Test]
    public async Task SearchAsync_WhenEmbeddingProviderIsUnavailable_DoesNotMislabelCurrentIndexedVectorsAsStale()
    {
        var databasePath = GetDatabasePath("search-current-identity-provider-outage.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);
        await SeedChunkAsync(databasePath, documentId, chunkId, "current lexical content");

        var unavailableProviderResolver = Substitute.For<ILocalModelProviderResolver>();
        unavailableProviderResolver.ResolveProvider(Arg.Any<string>())
                                   .Returns(_ => throw new InvalidOperationException("provider unavailable"));

        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            EmptyVectorSearch(),
            providerResolver: unavailableProviderResolver,
            ftsHits:
            [
                new FtsSearchHit
                {
                    ChunkId = chunkId,
                    DocumentId = documentId,
                    Bm25Score = -1.0
                }
            ]);

        var result = await service.SearchAsync(new KnowledgeSearchRequest
            {
                Query = "current lexical content",
                Limit = 5
            },
            CancellationToken.None);

        AssertEx.Equal(1, result.Results.Count);
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed, result.Results[0].DocumentStatus);
        AssertEx.False(result.Results[0].ServingLastKnownGood,
            "lexical fallback cannot infer vector staleness when no current query-vector identity was resolved");
    }

    [Test]
    public async Task SearchAsync_NativeNomicRepeatedQuery_UsesCachedCanonicalIdentityWithoutRegeneration()
    {
        var databasePath = GetDatabasePath("search-native-cache.sqlite");
        var options = Options.Create(new KnowledgeBaseOptions
        {
            EmbeddingVectorMode = KnowledgeEmbeddingVectorMode.Native
        });
        var provider = new FixedEmbeddingProvider(Descriptor(ResolvedGgufName));
        var vectorSearch = EmptyVectorSearch();
        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            vectorSearch,
            CreateProviderResolver(provider),
            new KnowledgeQueryEmbeddingCache(options, TimeProvider.System),
            options);

        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "repeat native query",
            Limit = 5
        }, CancellationToken.None);
        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "repeat native query",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, provider.GenerateCallCount);
        await vectorSearch.Received(2)
                          .SearchAsync(Arg.Any<ReadOnlyMemory<float>>(),
                              ResolvedGgufName,
                              ResolvedNativeIdentity,
                              Dimensions,
                              Arg.Any<int>(),
                              Arg.Any<Guid?>(),
                              Arg.Any<string>(),
                              Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SearchAsync_NonNomicRepeatedQuery_UsesCachedCanonicalIdentityWithoutRegeneration()
    {
        const string nonNomicModel = "bge-m3";
        var databasePath = GetDatabasePath("search-non-nomic-cache.sqlite");
        var options = Options.Create(new KnowledgeBaseOptions
        {
            EmbeddingModelName = RoutingId(nonNomicModel)
        });
        var provider = new FixedEmbeddingProvider(Descriptor(nonNomicModel));
        var vectorSearch = EmptyVectorSearch();
        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context,
            vectorSearch,
            CreateProviderResolver(provider),
            new KnowledgeQueryEmbeddingCache(options, TimeProvider.System),
            options);

        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "repeat non-nomic query",
            Limit = 5
        }, CancellationToken.None);
        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = "repeat non-nomic query",
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, provider.GenerateCallCount);
        await vectorSearch.Received(2)
                          .SearchAsync(Arg.Any<ReadOnlyMemory<float>>(),
                              nonNomicModel,
                              BgeNativeIdentity,
                              Dimensions,
                              Arg.Any<int>(),
                              Arg.Any<Guid?>(),
                              Arg.Any<string>(),
                              Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SearchAsync_CachedNativeWidthMismatch_ReembedsAndReplacesEntry()
    {
        var databasePath = GetDatabasePath("search-native-cache-mismatch.sqlite");
        const string query = "poisoned native cache query";
        var options = Options.Create(new KnowledgeBaseOptions
        {
            EmbeddingVectorMode = KnowledgeEmbeddingVectorMode.Native
        });
        var resolution = new EmbeddingModelResolution
        {
            RoutingModelId = RoutingId(ResolvedGgufName),
            ArtifactKey = ResolvedGgufName,
            IsConfident = true,
            RevisionFingerprint = ResolvedRevisionFingerprint
        };
        var cacheFamily = KnowledgeEmbeddingVectorPolicy.CreateCacheFamilyIdentity(resolution, options.Value.EmbeddingVectorMode);
        var cache = new KnowledgeQueryEmbeddingCache(options, TimeProvider.System);
        cache.Store(cacheFamily,
            query,
            new KnowledgeQueryEmbeddingCacheEntry
            {
                Vector = new float[KnowledgeEmbeddingVectorPolicy.MatryoshkaWidth],
                VectorIdentity = ResolvedNativeIdentity
            });
        var provider = new FixedEmbeddingProvider(Descriptor(ResolvedGgufName));
        var vectorSearch = EmptyVectorSearch();
        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context, vectorSearch, CreateProviderResolver(provider), cache, options);

        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = query,
            Limit = 5
        }, CancellationToken.None);
        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = query,
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, provider.GenerateCallCount);
        AssertEx.True(cache.TryGet(cacheFamily, query, out var repaired), "The invalid record must be replaced by the generated vector.");
        AssertEx.Equal(ResolvedNativeIdentity, repaired?.VectorIdentity);
        AssertEx.Equal(Dimensions, repaired?.Vector.Length);
    }

    [Test]
    public async Task SearchAsync_CachedNativeIdentityMismatchAtSameWidth_ReembedsAndReplacesEntry()
    {
        var databasePath = GetDatabasePath("search-native-cache-identity-mismatch.sqlite");
        const string query = "wrong native identity query";
        var options = Options.Create(new KnowledgeBaseOptions
        {
            EmbeddingVectorMode = KnowledgeEmbeddingVectorMode.Native
        });
        var resolution = new EmbeddingModelResolution
        {
            RoutingModelId = RoutingId(ResolvedGgufName),
            ArtifactKey = ResolvedGgufName,
            IsConfident = true,
            RevisionFingerprint = ResolvedRevisionFingerprint
        };
        var cacheFamily = KnowledgeEmbeddingVectorPolicy.CreateCacheFamilyIdentity(resolution, options.Value.EmbeddingVectorMode);
        var cache = new KnowledgeQueryEmbeddingCache(options, TimeProvider.System);
        cache.Store(cacheFamily,
            query,
            new KnowledgeQueryEmbeddingCacheEntry
            {
                Vector = new float[Dimensions],
                VectorIdentity = $"different-model::native:v1:{Dimensions}"
            });
        var provider = new FixedEmbeddingProvider(Descriptor(ResolvedGgufName));
        var vectorSearch = EmptyVectorSearch();
        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var service = CreateSearchService(context, vectorSearch, CreateProviderResolver(provider), cache, options);

        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = query,
            Limit = 5
        }, CancellationToken.None);
        await service.SearchAsync(new KnowledgeSearchRequest
        {
            Query = query,
            Limit = 5
        }, CancellationToken.None);

        AssertEx.Equal(1, provider.GenerateCallCount);
        AssertEx.True(cache.TryGet(cacheFamily, query, out var repaired), "The wrong-identity record must be replaced.");
        AssertEx.Equal(ResolvedNativeIdentity, repaired?.VectorIdentity);
        AssertEx.Equal(Dimensions, repaired?.Vector.Length);
    }

    [Test]
    public async Task DuringATransientProviderOutage_ResetReturnsEmptyAndListFlagsNoDocumentStale()
    {
        var databasePath = GetDatabasePath("catalog-outage.sqlite");
        var indexedId = Guid.NewGuid();

        await MigrateAsync(databasePath);
        // Stored under the RESOLVED GGUF name (the real, pre-outage identity) — NOT the plain configured name a
        // non-confident resolution would fall back to. If the confidence guard were missing, this row would compare
        // unequal to that fallback and get (wrongly) flagged stale and reset during the outage.
        await SeedDocumentAsync(databasePath, indexedId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);

        var options = Options.Create(new KnowledgeBaseOptions());

        IReadOnlyList<Guid> reset;
        IReadOnlyList<KnowledgeDocumentSummary> documents;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            var catalogService = new KnowledgeDocumentCatalogService(context,
                CreateOutageProviderResolver(),
                new EmbeddingModelResolver(options, new FakeNodeSettingsStore(new StoredNodeSettings())),
                options,
                TimeProvider.System);

            reset = await catalogService.ResetStaleDocumentsToPendingAsync(CancellationToken.None);
            documents = await catalogService.ListAsync(CancellationToken.None);
        }

        AssertEx.Empty(reset, "A non-confident resolution (transient provider outage) must never reset any document, "
                              + "or it would reset the entire indexed corpus during the outage.");

        var indexed = documents.Single(document => document.DocumentId == indexedId);
        AssertEx.False(indexed.StaleModel,
            "A non-confident resolution must never flag a document stale, even though its stored name differs from the fallback.");
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(databasePath, indexedId));
    }

    [Test]
    public async Task ResetStale_UntaggedEmbeddingGemmaCorpusIsRequeued_WhileANomicCorpusStaysIndexed()
    {
        var gemmaDatabase = GetDatabasePath("catalog-gemma-untagged.sqlite");
        var nomicDatabase = GetDatabasePath("catalog-nomic-unchanged.sqlite");
        var untaggedId = Guid.NewGuid();
        var taggedId = Guid.NewGuid();
        var nomicId = Guid.NewGuid();
        var gemma = await ResolveGemmaAsync();

        await MigrateAsync(gemmaDatabase);
        await MigrateAsync(nomicDatabase);
        await SeedDocumentAsync(gemmaDatabase, untaggedId, SecondEmbedderName, KnowledgeDocumentStatus.Indexed, UntaggedGemmaIdentity(gemma), Dimensions);
        await SeedDocumentAsync(gemmaDatabase, taggedId, SecondEmbedderName, KnowledgeDocumentStatus.Indexed, TaggedGemmaIdentity(gemma), Dimensions);
        // The nomic row carries the pre-profile identity literal: nomic has no tag, so nothing about it changed.
        await SeedDocumentAsync(nomicDatabase, nomicId, ResolvedGgufName, KnowledgeDocumentStatus.Indexed);

        IReadOnlyList<Guid> gemmaReset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(gemmaDatabase, _keyHolder))
        {
            gemmaReset = await CreateGemmaCatalogService(context).ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        IReadOnlyList<Guid> nomicReset;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(nomicDatabase, _keyHolder))
        {
            nomicReset = await CreateCatalogService(context).ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        AssertEx.True(gemma.IsConfident, "the stale check runs only on a confident resolution.");
        AssertEx.Equal(untaggedId, gemmaReset.Single(), "only the corpus indexed without the profile tag goes stale.");
        AssertEx.Equal(KnowledgeDocumentStatus.Pending.ToString(), await ReadStatusAsync(gemmaDatabase, untaggedId));
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(gemmaDatabase, taggedId), "control: the tagged identity is current.");
        AssertEx.Empty(nomicReset, "a nomic corpus keeps its identity across the profile change.");
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed.ToString(), await ReadStatusAsync(nomicDatabase, nomicId));
    }

    [Test]
    public async Task SearchAsync_BeforeTheReset_ServesAnUntaggedGemmaCorpusLexicallyAsLastKnownGood()
    {
        var databasePath = GetDatabasePath("search-gemma-untagged.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();
        var gemma = await ResolveGemmaAsync();

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, SecondEmbedderName, KnowledgeDocumentStatus.Indexed, UntaggedGemmaIdentity(gemma), Dimensions);
        await SeedChunkAsync(databasePath, documentId, chunkId, "gemma lexical content");
        await SeedVectorAsync(databasePath, documentId, chunkId, UntaggedGemmaIdentity(gemma));

        await using var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var vectorSearch = new ManagedCosineVectorSearch(context);
        var underOldIdentity = await SearchGemmaVectorsAsync(vectorSearch, UntaggedGemmaIdentity(gemma));
        var underCurrentIdentity = await SearchGemmaVectorsAsync(vectorSearch, TaggedGemmaIdentity(gemma));
        var result = await CreateGemmaSearchService(context, vectorSearch, chunkId, documentId)
            .SearchAsync(new KnowledgeSearchRequest
            {
                Query = "gemma lexical content",
                Limit = 5
            }, CancellationToken.None);

        AssertEx.Equal(chunkId, underOldIdentity.Single().ChunkId, "control: the stored vector matches the query vector under its own identity.");
        AssertEx.Empty(underCurrentIdentity, "the vector arm must never serve an untagged vector under the tagged identity.");
        var hit = result.Results.Single();
        AssertEx.Equal(KnowledgeDocumentStatus.Indexed, hit.DocumentStatus);
        AssertEx.True(hit.ServingLastKnownGood, "a hit built with the untagged identity is last-known-good until the reindex.");
        AssertEx.Equal(nameof(KnowledgeSearchDegradation.EmbedderChanged), string.Join(",", result.Degradations),
            "the query embedded, so the response is not LexicalOnly; the identity mismatch is promoted once.");
    }

    [Test]
    public async Task RunAsync_WhenTheReplacementEmbedFails_KeepsTheOldIdentityAndServesItAsLastKnownGood()
    {
        var databasePath = GetDatabasePath("ingestion-gemma-failed-replacement.sqlite");
        var documentId = Guid.NewGuid();
        var chunkId = Guid.NewGuid();
        var gemma = await ResolveGemmaAsync();
        var untagged = UntaggedGemmaIdentity(gemma);

        await MigrateAsync(databasePath);
        await SeedDocumentAsync(databasePath, documentId, SecondEmbedderName, KnowledgeDocumentStatus.Indexed, untagged, Dimensions);
        await SeedChunkAsync(databasePath, documentId, chunkId, "gemma lexical content");
        await SeedVectorAsync(databasePath, documentId, chunkId, untagged);

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            _ = await CreateGemmaCatalogService(context).ResetStaleDocumentsToPendingAsync(CancellationToken.None);
        }

        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            var failing = new FixedEmbeddingProvider(Descriptor(SecondEmbedderName))
            {
                FailGenerate = true
            };
            await CreateIngestionService(context, providerResolver: CreateProviderResolver(failing), resolverStore: PinnedStore(SecondEmbedderName))
                .RunAsync(documentId, CancellationToken.None);
        }

        AssertEx.Equal(KnowledgeDocumentStatus.Failed.ToString(), await ReadStatusAsync(databasePath, documentId));
        AssertEx.Equal(untagged, (await ReadDocumentVectorIdentityAsync(databasePath, documentId)).Identity);
        AssertEx.Equal(untagged, (await ReadVectorIdentitiesAsync(databasePath, documentId)).Single().Identity,
            "a failed replacement writes no vector, so the document never holds two identities.");

        await using var searchContext = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var vectorSearch = new ManagedCosineVectorSearch(searchContext);
        var underCurrentIdentity = await SearchGemmaVectorsAsync(vectorSearch, TaggedGemmaIdentity(gemma));
        var result = await CreateGemmaSearchService(searchContext, vectorSearch, chunkId, documentId)
            .SearchAsync(new KnowledgeSearchRequest
            {
                Query = "gemma lexical content",
                Limit = 5
            }, CancellationToken.None);

        AssertEx.Empty(underCurrentIdentity, "the old vector stays out of the vector arm.");
        var hit = result.Results.Single();
        AssertEx.Equal(KnowledgeDocumentStatus.Failed, hit.DocumentStatus);
        AssertEx.True(hit.ServingLastKnownGood, "the failed document's old chunks are served as last-known-good.");
        AssertEx.Equal(nameof(KnowledgeSearchDegradation.EmbedderChanged), string.Join(",", result.Degradations));
    }

    private static async Task<EmbeddingModelResolution> ResolveGemmaAsync() =>
        await new EmbeddingModelResolver(Options.Create(new KnowledgeBaseOptions()), PinnedStore(SecondEmbedderName))
            .ResolveAsync(new FixedEmbeddingProvider(Descriptor(SecondEmbedderName)), CancellationToken.None);

    // The identity a gemma corpus got before profiles existed, and the one it gets now; both spelled out, not derived.
    private static string UntaggedGemmaIdentity(EmbeddingModelResolution gemma) =>
        $"{gemma.ArtifactKey}@{gemma.RevisionFingerprint}::native:v1:{Dimensions}";

    private static string TaggedGemmaIdentity(EmbeddingModelResolution gemma) =>
        $"{gemma.ArtifactKey}@{gemma.RevisionFingerprint}::{GemmaIdentityTag}+native:v1:{Dimensions}";

    // The query vector the fake generator returns, so a stored copy would score ~1 if the identity filter let it through.
    private static float[] QueryVector()
    {
        var vector = new float[Dimensions];
        Array.Fill(vector, 0.1f);
        return vector;
    }

    private static Task<IReadOnlyList<VectorSearchHit>> SearchGemmaVectorsAsync(ManagedCosineVectorSearch vectorSearch, string identity) =>
        vectorSearch.SearchAsync(QueryVector(), SecondEmbedderName, identity, Dimensions, 10, documentId: null, CancellationToken.None);

    private static KnowledgeDocumentCatalogService CreateGemmaCatalogService(NodeChatDbContext context)
    {
        var options = Options.Create(new KnowledgeBaseOptions());
        return new KnowledgeDocumentCatalogService(context,
            CreateProviderResolver(new FixedEmbeddingProvider(Descriptor(SecondEmbedderName))),
            new EmbeddingModelResolver(options, PinnedStore(SecondEmbedderName)),
            options,
            TimeProvider.System);
    }

    // A gemma-pinned node with the real vector search; the lexical arm returns the seeded chunk.
    private static KnowledgeSearchService CreateGemmaSearchService(NodeChatDbContext context, IVectorSearch vectorSearch, Guid chunkId, Guid documentId) =>
        CreateSearchService(context,
            vectorSearch,
            CreateProviderResolver(new FixedEmbeddingProvider(Descriptor(SecondEmbedderName))),
            ftsHits:
            [
                new FtsSearchHit
                {
                    ChunkId = chunkId,
                    DocumentId = documentId,
                    Bm25Score = -1.0
                }
            ],
            settingsStore: PinnedStore(SecondEmbedderName));

    private static KnowledgeIngestionService CreateIngestionService(NodeChatDbContext context,
        INodeSettingsStore? settingsStore = null,
        ILocalModelProviderResolver? providerResolver = null,
        INodeSettingsStore? resolverStore = null)
    {
        var options = Options.Create(new KnowledgeBaseOptions());

        var blobStore = Substitute.For<IKnowledgeDocumentBlobStore>();
        blobStore.ReadBytesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult<byte[]?>(new byte[]
                 {
                     1,
                     2,
                     3
                 }));

        var extractor = Substitute.For<IDocumentTextExtractor>();
        extractor.ExtractStructuredAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(new DocumentStructuredExtractionResult
                 {
                     Status = DocumentExtractionStatus.Extracted,
                     Document = BuildExtractedDocument(),
                     Error = null
                 }));

        return new KnowledgeIngestionService(context,
            blobStore,
            extractor,
            new HeaderBoundaryChunkingService(options),
            CreateEmbedder(options, providerResolver, resolverStore),
            new KnowledgeIndexWriter(context, TimeProvider.System),
            Substitute.For<IKnowledgeIndexingNotifier>(),
            TimeProvider.System,
            NullLogger<KnowledgeIngestionService>.Instance,
            settingsStore: settingsStore);
    }

    private static FakeNodeSettingsStore PinnedStore(string pin) =>
        new(new StoredNodeSettings
        {
            KnowledgeEmbeddingModelName = RoutingId(pin)
        });

    // The engine names a local model by routing id; the artifact key stays the vector identity.
    private static string RoutingId(string artifactKey) =>
        RuntimeModelId.Format(RuntimeIds.LlamaCpp, artifactKey);

    private static KnowledgeDocumentCatalogService CreateCatalogService(NodeChatDbContext context,
        KnowledgeEmbeddingVectorMode vectorMode = KnowledgeEmbeddingVectorMode.Matryoshka512)
    {
        var options = Options.Create(new KnowledgeBaseOptions
        {
            EmbeddingVectorMode = vectorMode
        });
        return new KnowledgeDocumentCatalogService(context, CreateResolvingProviderResolver(), new EmbeddingModelResolver(options, new FakeNodeSettingsStore(new StoredNodeSettings())), options,
            TimeProvider.System);
    }

    private static KnowledgeSearchService CreateSearchService(NodeChatDbContext context,
        IVectorSearch vectorSearch,
        ILocalModelProviderResolver? providerResolver = null,
        IKnowledgeQueryEmbeddingCache? queryEmbeddingCache = null,
        IOptions<KnowledgeBaseOptions>? options = null,
        IReadOnlyList<FtsSearchHit>? ftsHits = null,
        INodeSettingsStore? settingsStore = null)
    {
        options ??= Options.Create(new KnowledgeBaseOptions());

        var ftsSearch = Substitute.For<IFtsSearch>();
        ftsSearch.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<Guid?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(ftsHits ?? (IReadOnlyList<FtsSearchHit>)[]));

        var vectorSearchFactory = Substitute.For<IVectorSearchFactory>();
        vectorSearchFactory.Create().Returns(vectorSearch);

        return new KnowledgeSearchService(context,
            providerResolver ?? CreateResolvingProviderResolver(),
            new EmbeddingModelResolver(options, settingsStore ?? new FakeNodeSettingsStore(new StoredNodeSettings())),
            new KnowledgeEmbeddingPrefixer(),
            ftsSearch,
            vectorSearchFactory,
            new ReciprocalRankFusion(),
            Substitute.For<IRerankerClient>(),
            Substitute.For<IContextExpansionService>(),
            queryEmbeddingCache ?? Substitute.For<IKnowledgeQueryEmbeddingCache>(),
            options,
            KnowledgeSearchRuntimeSettings.From(options),
            NullLogger<KnowledgeSearchService>.Instance);
    }

    private static IVectorSearch EmptyVectorSearch()
    {
        var vectorSearch = Substitute.For<IVectorSearch>();
        vectorSearch.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(),
                        Arg.Any<string>(),
                        Arg.Any<string>(),
                        Arg.Any<int>(),
                        Arg.Any<int>(),
                        Arg.Any<Guid?>(),
                        Arg.Any<string>(),
                        Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<IReadOnlyList<VectorSearchHit>>([]));
        return vectorSearch;
    }

    private static KnowledgeChunkEmbedder CreateEmbedder(IOptions<KnowledgeBaseOptions> options,
        ILocalModelProviderResolver? providerResolver = null,
        INodeSettingsStore? resolverStore = null)
    {
        return new KnowledgeChunkEmbedder(providerResolver ?? CreateResolvingProviderResolver(),
            new EmbeddingModelResolver(options, resolverStore ?? new FakeNodeSettingsStore(new StoredNodeSettings())),
            new KnowledgeEmbeddingPrefixer(),
            options,
            Substitute.For<ILlamaServerProcessSupervisor>());
    }

    // A provider resolver whose provider installs the GGUF embedding model (so the resolver picks the GGUF name, which
    // differs from the configured "nomic-embed-text") and generates fixed-dimension non-zero vectors — no network.
    private static ILocalModelProviderResolver CreateResolvingProviderResolver()
    {
        var provider = new FixedEmbeddingProvider(Descriptor(ResolvedGgufName), Descriptor("qwen2.5:Q4_K_M"));
        return CreateProviderResolver(provider);
    }

    private static ILocalModelProviderResolver CreateProviderResolver(ILocalModelProvider provider)
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        resolver.ResolveProvider(Arg.Any<string>()).Returns(provider);
        return resolver;
    }

    // A provider resolver whose provider fails to list installed models (a transient outage), so the embedding-model
    // resolver's outcome is NOT confident — the catalog must never treat this fallback as the vectors' real identity.
    private static ILocalModelProviderResolver CreateOutageProviderResolver()
    {
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ListModelsAsync(Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<LocalModelDescriptor>>>(_ => throw new HttpRequestException("provider down"));

        var resolver = Substitute.For<ILocalModelProviderResolver>();
        resolver.ResolveProvider(Arg.Any<string>()).Returns(provider);
        return resolver;
    }


    // A copy of the shared at-head template, not a replay of the whole declared chain: this suite exercises a service
    // over the schema, never the migrator that produced it. See MigratedDatabaseTemplate.
    private static async Task MigrateAsync(string databasePath)
    {
        await MigratedDatabaseTemplate.CopyChatHeadAsync(databasePath);
    }

    private async Task SeedDocumentAsync(string databasePath,
        Guid documentId,
        string embeddingModel,
        KnowledgeDocumentStatus status,
        string? vectorIdentity = null,
        int vectorDimension = 0)
    {
        var isResolvedIndexed = status == KnowledgeDocumentStatus.Indexed && string.Equals(embeddingModel, ResolvedGgufName, StringComparison.Ordinal);
        var identity = vectorIdentity ?? (isResolvedIndexed ? ResolvedVectorIdentity : KnowledgeEmbeddingVectorPolicy.LegacyIdentity);
        var defaultDimension = isResolvedIndexed ? 512 : 0;
        var dimension = vectorIdentity is null ? defaultDimension : vectorDimension;
        byte[] encryptedName;
        await using (var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder))
        {
            encryptedName = context.EncryptKnowledgeFileName("document.txt", documentId);
        }

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO knowledge_documents (document_id, original_file_name, mime_type, extension, size_bytes, content_hash, storage_path,
                                             status, chunk_count, embedding_model, vector_identity, vector_dim, created_at_utc, updated_at_utc,
                                             parser_version, chunker_version)
            VALUES ($id, $name, 'text/plain', '.txt', 10, $hash, $path, $status, 0, $model, $identity, $dim, 1, 1,
                    $parser, $chunker);
            """;
        command.Parameters.AddWithValue("$id", documentId);
        command.Parameters.AddWithValue("$name", encryptedName);
        command.Parameters.AddWithValue("$hash", "hash-" + documentId.ToString("N"));
        command.Parameters.AddWithValue("$path", documentId.ToString("D") + ".txt");
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$model", embeddingModel);
        command.Parameters.AddWithValue("$identity", identity);
        command.Parameters.AddWithValue("$dim", dimension);
        command.Parameters.AddWithValue("$parser", KnowledgeIndexVersions.Parser);
        command.Parameters.AddWithValue("$chunker", KnowledgeIndexVersions.Chunker);
        _ = await command.ExecuteNonQueryAsync();
    }

    private static async Task SetIndexVersionsAsync(string databasePath, Guid documentId, string parserVersion, string chunkerVersion)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE knowledge_documents SET parser_version = $parser, chunker_version = $chunker WHERE document_id = $id;";
        command.Parameters.AddWithValue("$parser", parserVersion);
        command.Parameters.AddWithValue("$chunker", chunkerVersion);
        command.Parameters.AddWithValue("$id", documentId);
        _ = await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ReadDocumentModelAsync(string databasePath, Guid documentId)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT embedding_model FROM knowledge_documents WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        var result = await command.ExecuteScalarAsync();
        return (string)result!;
    }

    private static async Task SeedChunkAsync(string databasePath, Guid documentId, Guid chunkId, string content)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO knowledge_document_chunks (chunk_id, document_id, chunk_index, content, token_count)
            VALUES ($chunk, $document, 0, $content, 4);
            """;
        command.Parameters.AddWithValue("$chunk", chunkId);
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$content", content);
        _ = await command.ExecuteNonQueryAsync();
    }

    // Stored the way KnowledgeIndexWriter stores it (L2-normalized), under the gemma model and the given identity.
    private static async Task SeedVectorAsync(string databasePath, Guid documentId, Guid chunkId, string identity)
    {
        var embedding = MemoryMarshal.AsBytes<float>(QueryVector()).ToArray();
        _ = KnowledgeVectorMath.NormalizeBytesInPlace(embedding);
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO knowledge_chunk_vectors (chunk_id, document_id, dim, embedding, embedding_model, vector_identity)
            VALUES ($chunk, $document, $dim, $blob, $model, $identity);
            """;
        command.Parameters.AddWithValue("$chunk", chunkId);
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$dim", Dimensions);
        command.Parameters.AddWithValue("$blob", embedding);
        command.Parameters.AddWithValue("$model", SecondEmbedderName);
        command.Parameters.AddWithValue("$identity", identity);
        _ = await command.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlyList<string>> ReadVectorModelsAsync(string databasePath, Guid documentId)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT embedding_model FROM knowledge_chunk_vectors WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        var models = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            models.Add(reader.GetString(0));
        }

        return models;
    }

    private static async Task<(string Identity, int Dimension)> ReadDocumentVectorIdentityAsync(string databasePath, Guid documentId)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT vector_identity, vector_dim FROM knowledge_documents WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        await using var reader = await command.ExecuteReaderAsync();
        _ = await reader.ReadAsync();
        return (reader.GetString(0), reader.GetInt32(1));
    }

    private static async Task<IReadOnlyList<(string Identity, int Dimension)>> ReadVectorIdentitiesAsync(string databasePath, Guid documentId)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT vector_identity, dim FROM knowledge_chunk_vectors WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        var identities = new List<(string, int)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            identities.Add((reader.GetString(0), reader.GetInt32(1)));
        }

        return identities;
    }

    private static async Task<string> ReadStatusAsync(string databasePath, Guid documentId)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM knowledge_documents WHERE document_id = $id;";
        command.Parameters.AddWithValue("$id", documentId);
        var result = await command.ExecuteScalarAsync();
        return (string)result!;
    }

    private static IngestionDocument BuildExtractedDocument()
    {
        var document = new IngestionDocument("test-document");
        var section = new IngestionDocumentSection();
        section.Elements.Add(new IngestionDocumentHeader("Heading")
        {
            Text = "Heading",
            Level = 1
        });
        section.Elements.Add(new IngestionDocumentParagraph("some indexable body text")
        {
            Text = "some indexable body text"
        });
        document.Sections.Add(section);
        return document;
    }

    private static LocalModelDescriptor Descriptor(string modelName)
    {
        return new LocalModelDescriptor
        {
            ModelName = RoutingId(modelName),
            ProviderName = EngineRuntimeModelProvider.Name,
            RuntimeId = RuntimeIds.LlamaCpp,
            ArtifactKey = modelName,
            ServesEmbeddings = true,
            IsAvailable = true,
            SizeBytes = 1024,
            ModifiedAt = DateTimeOffset.UnixEpoch,
            RevisionFingerprint = "test-revision",
            MaxContextTokens = null,
            Capabilities = []
        };
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }

    // Node-local provider fake: installs a configurable model set and returns fixed non-zero embedding vectors so the
    // resolver, chunk embedder, and search query embedding all work without a network round-trip.
    private sealed class FixedEmbeddingProvider : ILocalModelProvider
    {
        private readonly LocalModelDescriptor[] _models;
        private int _generateCallCount;

        public FixedEmbeddingProvider(params LocalModelDescriptor[] models)
        {
            _models = models;
        }

        public string ProviderName => EngineRuntimeModelProvider.Name;

        public int GenerateCallCount => Volatile.Read(ref _generateCallCount);

        /// <summary>When set, every embed call fails like an unreachable embedding server.</summary>
        public bool FailGenerate { get; init; }

        public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(LocalModelSelection selection) =>
            new FixedGenerator(this);

        public Task<IReadOnlyList<LocalModelDescriptor>> ListModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LocalModelDescriptor>>(_models);

        public IChatClient CreateChatClient(LocalModelSelection selection) =>
            throw new NotSupportedException();

        public Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task PullModelAsync(string modelName, IProgress<PullProgress>? progress, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task DeleteModelAsync(string modelName, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task WarmModelAsync(string modelName, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task UnloadModelAsync(string modelName, CancellationToken ct) =>
            throw new NotSupportedException();

        private sealed class FixedGenerator : IEmbeddingGenerator<string, Embedding<float>>
        {
            private readonly FixedEmbeddingProvider _owner;

            public FixedGenerator(FixedEmbeddingProvider owner)
            {
                _owner = owner;
            }

            public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
                EmbeddingGenerationOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _owner._generateCallCount);
                if (_owner.FailGenerate)
                {
                    throw new HttpRequestException("embedding server unreachable");
                }

                var embeddings = values.Select(static _ =>
                {
                    var vector = new float[Dimensions];
                    Array.Fill(vector, 0.1f);
                    return new Embedding<float>(vector);
                });
                return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(embeddings));
            }

            public object? GetService(Type serviceType, object? serviceKey = null) =>
                null;

            public void Dispose()
            {
            }
        }
    }
}
