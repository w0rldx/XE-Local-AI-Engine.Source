namespace XE_Local_AI_Engine.Tests.Knowledge;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The embedding-model resolver maps the configured embedding name to a model actually installed on the resolved
///     provider so knowledge-base embedding works out of the box:
///     - exact configured name installed → keep it, CONFIDENT;
///     - no exact match and nothing pinned → <see cref="RecommendedEmbeddingModel.PickInstalled" />, CONFIDENT;
///     - nothing matching installed → keep the configured name, NOT confident (the caller's graceful failure path fires);
///     - a transport failure while listing models degrades to the configured name, NOT confident, never throwing.
///     The confidence bit lets a consumer (the catalog's staleness check) distinguish a real resolution from a bare
///     fallback, so a transient outage never gets compared against as if it were an actual vector identity.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class EmbeddingModelResolverTests
{
    private const string ConfiguredKey = "nomic-embed-text";
    private const string ConfiguredName = "rt:llamacpp/" + ConfiguredKey;

    [Test]
    public async Task ResolveAsync_WhenExactConfiguredNameInstalled_ReturnsConfiguredName()
    {
        var provider = ProviderWithModels(Descriptor("nomic-embed-text"), Descriptor("qwen2.5:Q4_K_M"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal(ConfiguredKey, resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident, "An exact configured-name match is a confident resolution.");
        AssertEx.True(resolution.InventoryRead);
        AssertEx.True(resolution.RevisionFingerprint.StartsWith("inventory-v1:", StringComparison.Ordinal));
    }

    [Test]
    public async Task ResolveAsync_WhenNoExactMatchButEmbeddingGgufInstalled_ReturnsGgufName()
    {
        var provider = ProviderWithModels(Descriptor("qwen2.5:Q4_K_M"),
            Descriptor("nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal("nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M", resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident, "A matched embedding GGUF fallback is still a confident resolution.");
    }

    [Test]
    public async Task ResolveAsync_WhenMultipleEmbeddingGgufsInstalled_PicksFirstByOrdinalName()
    {
        var provider = ProviderWithModels(Descriptor("mxbai-embed-large:Q8_0"),
            Descriptor("bge-small:Q4"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        // Deterministic ordinal-ignore-case order: "bge-small:Q4" sorts before "mxbai-embed-large:Q8_0".
        AssertEx.Equal("bge-small:Q4", resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident);
    }

    [Test]
    public async Task ResolveAsync_WhenUnpinnedWithTheRecommendedModelAndAnEarlierSortedEmbedder_PicksTheRecommended()
    {
        var provider = ProviderWithModels(Descriptor("CompendiumLabs/bge-m3-gguf:F16"),
            Descriptor(RecommendedEmbeddingModel.CanonicalModelName));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal("ggml-org/embeddinggemma-2-GGUF:Q8_0", resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident);
    }

    [Test]
    public async Task ResolveAsync_WhenUnpinnedWithNomicAndBgeM3_PicksBgeM3ByName()
    {
        var provider = ProviderWithModels(Descriptor("nomic-ai/nomic-embed-text-v1.5-GGUF:F16"),
            Descriptor("CompendiumLabs/bge-m3-gguf:F16"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal("CompendiumLabs/bge-m3-gguf:F16", resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident);
    }

    [Test]
    public async Task ResolveAsync_WhenConfiguredNameInstalled_BeatsTheRecommendedModel()
    {
        var provider = ProviderWithModels(Descriptor(RecommendedEmbeddingModel.CanonicalModelName), Descriptor("nomic-embed-text"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal(ConfiguredKey, resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident);
    }

    [Test]
    public async Task ResolveAsync_WhenSameNameInstallationIsReplaced_ChangesRevisionFingerprint()
    {
        var original = ProviderWithModels(Descriptor("nomic-embed-text", revisionFingerprint: "sha256:original"));
        var replacement = ProviderWithModels(Descriptor("nomic-embed-text", revisionFingerprint: "sha256:replacement"));
        var resolver = CreateResolver();

        var first = await resolver.ResolveAsync(original, CancellationToken.None);
        var second = await resolver.ResolveAsync(replacement, CancellationToken.None);

        AssertEx.Equal(first.ArtifactKey, second.ArtifactKey, "The installed model name intentionally remains stable.");
        AssertEx.NotEqual(first.RevisionFingerprint, second.RevisionFingerprint,
            "A same-name replacement must invalidate vector, staleness, and cache identities.");
    }

    [Test]
    public async Task ResolveAsync_WhenImmutableRevisionMatches_IgnoresMutableInventoryMetadata()
    {
        var firstInventory = ProviderWithModels(Descriptor("nomic-embed-text",
            sizeBytes: 1024,
            modifiedAt: DateTimeOffset.UnixEpoch,
            revisionFingerprint: "sha256:same-content"));
        var refreshedInventory = ProviderWithModels(Descriptor("nomic-embed-text",
            sizeBytes: 2048,
            modifiedAt: DateTimeOffset.UnixEpoch.AddDays(1),
            revisionFingerprint: "sha256:same-content"));
        var resolver = CreateResolver();

        var first = await resolver.ResolveAsync(firstInventory, CancellationToken.None);
        var refreshed = await resolver.ResolveAsync(refreshedInventory, CancellationToken.None);

        AssertEx.Equal(first.RevisionFingerprint, refreshed.RevisionFingerprint,
            "An immutable provider digest is authoritative; mutable inventory metadata must not churn the vector identity.");
    }

    [Test]
    public async Task ResolveAsync_WhenNothingMatchingInstalled_ReturnsConfiguredNameNotConfident()
    {
        var provider = ProviderWithModels(Descriptor("qwen2.5:Q4_K_M"), Descriptor("llama-3.1-8b-instruct:Q6_K"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal(ConfiguredKey, resolution.ArtifactKey);
        AssertEx.False(resolution.IsConfident, "Nothing installed matched, so this is a bare fallback, not a real resolution.");
        AssertEx.False(resolution.PinnedModelMissing, "Nothing is pinned, so nothing pinned can be missing.");
        AssertEx.True(resolution.InventoryRead, "The inventory answered, so the missing embedder is proven, not assumed.");
    }

    [Test]
    public async Task ResolveAsync_WhenPinnedModelInstalled_PinWinsOverConfiguredNameAndEarlierSortedEmbedder()
    {
        // The configured name is installed AND an embedder sorts before the pin; the pin still wins.
        var provider = ProviderWithModels(Descriptor(RecommendedEmbeddingModel.CanonicalModelName),
            Descriptor("nomic-embed-text"),
            Descriptor("nomic-ai/nomic-embed-text-v1.5-GGUF:Q8_0"));
        var resolver = CreateResolver(pin: "rt:llamacpp/nomic-ai/nomic-embed-text-v1.5-GGUF:Q8_0");

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal("nomic-ai/nomic-embed-text-v1.5-GGUF:Q8_0", resolution.ArtifactKey);
        AssertEx.True(resolution.IsConfident);
        AssertEx.False(resolution.PinnedModelMissing);
    }

    [Test]
    public async Task ResolveAsync_WhenPinnedModelMissing_IsNotConfidentAndNeverFallsBackToAnotherEmbedder()
    {
        // The silent switch this pin exists to stop: another embedder installed, the pinned one gone.
        var provider = ProviderWithModels(Descriptor(RecommendedEmbeddingModel.CanonicalModelName), Descriptor("nomic-embed-text"));
        var resolver = CreateResolver(pin: "rt:llamacpp/nomic-ai/nomic-embed-text-v1.5-GGUF:Q8_0");

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal("nomic-ai/nomic-embed-text-v1.5-GGUF:Q8_0", resolution.ArtifactKey);
        AssertEx.False(resolution.IsConfident, "A missing pin is never a vector identity.");
        AssertEx.True(resolution.PinnedModelMissing);
        AssertEx.True(resolution.InventoryRead);
    }

    [Test]
    public async Task ResolveAsync_WhenNoModelsInstalled_ReturnsConfiguredNameNotConfident()
    {
        var provider = ProviderWithModels();
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal(ConfiguredKey, resolution.ArtifactKey);
        AssertEx.False(resolution.IsConfident);
    }

    [Test]
    public async Task ResolveAsync_WhenListModelsThrowsTransportError_DegradesToConfiguredNameNotConfident()
    {
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ListModelsAsync(Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<LocalModelDescriptor>>>(_ => throw new HttpRequestException("provider down"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal(ConfiguredKey, resolution.ArtifactKey);
        AssertEx.False(resolution.IsConfident, "A transport failure is a degrade, not a real resolution.");
        AssertEx.False(resolution.InventoryRead, "A failed inventory read proves nothing about what is installed.");
    }

    // The engine drops a runtime whose listing failed, so through it alone a pinned embedder would read as removed instead of unknown.
    [Test]
    public async Task ResolveAsync_WhenTheEnginesLlamaListingFails_IsAnUnreadInventory_NotAMissingPin()
    {
        var registry = new InferenceRuntimeRegistry([
            new FakeInferenceRuntime(RuntimeIds.LlamaCpp)
            {
                ListingFailure = new IOException("registry unreadable")
            }
        ]);
        var engine = new EngineRuntimeModelProvider(registry, TimeProvider.System, NullLogger<EngineRuntimeModelProvider>.Instance);
        var resolver = new EmbeddingModelResolver(Options.Create(new KnowledgeBaseOptions()),
            new FakeNodeSettingsStore(new StoredNodeSettings
            {
                KnowledgeEmbeddingModelName = ConfiguredName
            }),
            registry);

        var resolution = await resolver.ResolveAsync(engine, CancellationToken.None);

        AssertEx.False(resolution.IsConfident);
        AssertEx.False(resolution.InventoryRead, "A failed llama.cpp listing proves nothing about what is installed.");
        AssertEx.False(resolution.PinnedModelMissing, "An unread inventory must not report the pinned embedder as removed.");
    }

    [Test]
    public async Task ResolveAsync_WhenCallerCancels_PropagatesOperationCanceledException()
    {
        // A genuine caller cancellation (the token that fired IS the caller's token) must propagate — it is not a
        // transport timeout and must not be swallowed into a silent "degrade to configured name".
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ListModelsAsync(Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<LocalModelDescriptor>>>(_ => throw new OperationCanceledException(cts.Token));
        var resolver = CreateResolver();

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => resolver.ResolveAsync(provider, cts.Token));
    }

    [Test]
    public async Task ResolveAsync_WhenListModelsThrowsTaskCanceledWithoutCallerCancellation_DegradesToConfiguredNameNotConfident()
    {
        // TaskCanceledException (an OperationCanceledException subtype) with the CALLER's token still unset is an
        // HttpClient/provider request timeout, not a real cancellation — it must degrade like the other transport
        // failures, never propagate and crash ingestion.
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ListModelsAsync(Arg.Any<CancellationToken>())
                .Returns<Task<IReadOnlyList<LocalModelDescriptor>>>(_ => throw new TaskCanceledException("provider request timed out"));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.Equal(ConfiguredKey, resolution.ArtifactKey);
        AssertEx.False(resolution.IsConfident, "A request timeout is a degrade, not a real resolution.");
        AssertEx.False(resolution.InventoryRead);
    }

    [Test]
    public async Task ResolveAsync_WhenThePinIsABareName_IsStaleNotConfidentAndListsNothing()
    {
        // A pin from before routing ids: flagged stale, never matched against the inventory, never a vector identity.
        var provider = ProviderWithModels(Descriptor("nomic-embed-text"));
        var resolver = CreateResolver(pin: "nomic-embed-text");

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.True(resolution.PinnedModelStale);
        AssertEx.False(resolution.IsConfident);
        AssertEx.Equal("nomic-embed-text", resolution.RoutingModelId);
        _ = provider.DidNotReceive().ListModelsAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveAsync_SkipsModelsWhoseRuntimeServesNoEmbeddings()
    {
        // The configured name is listed but its runtime serves no embeddings (a vLLM model): it is not an embedder.
        var provider = ProviderWithModels(Descriptor("nomic-embed-text", servesEmbeddings: false));
        var resolver = CreateResolver();

        var resolution = await resolver.ResolveAsync(provider, CancellationToken.None);

        AssertEx.False(resolution.IsConfident);
        AssertEx.True(resolution.InventoryRead);
    }

    [Test]
    public async Task ResolveAsync_RePinningTheConfiguredModel_KeepsTheVectorIdentity()
    {
        // Re-selecting the same model as an rt: pin must not change the identity kept vectors are compared with.
        var provider = ProviderWithModels(Descriptor("nomic-embed-text"));

        var configured = await CreateResolver().ResolveAsync(provider, CancellationToken.None);
        var pinned = await CreateResolver(pin: ConfiguredName).ResolveAsync(provider, CancellationToken.None);

        AssertEx.True(configured.IsConfident && pinned.IsConfident);
        AssertEx.Equal(configured.ArtifactKey, pinned.ArtifactKey);
        AssertEx.Equal(configured.RevisionFingerprint, pinned.RevisionFingerprint);
        AssertEx.Equal(ConfiguredName, pinned.RoutingModelId);
    }

    private static EmbeddingModelResolver CreateResolver(string? pin = null)
    {
        return new EmbeddingModelResolver(Options.Create(new KnowledgeBaseOptions
        {
            EmbeddingModelName = ConfiguredName
        }), new FakeNodeSettingsStore(new StoredNodeSettings
        {
            KnowledgeEmbeddingModelName = pin
        }));
    }

    private static ILocalModelProvider ProviderWithModels(params LocalModelDescriptor[] models)
    {
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ListModelsAsync(Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>(models));
        return provider;
    }

    private static LocalModelDescriptor Descriptor(string modelName,
        long sizeBytes = 1024,
        DateTimeOffset? modifiedAt = null,
        string? revisionFingerprint = "sha256:test-fixture",
        bool servesEmbeddings = true)
    {
        return new LocalModelDescriptor
        {
            ModelName = "rt:llamacpp/" + modelName,
            ProviderName = "engine",
            RuntimeId = "llamacpp",
            ArtifactKey = modelName,
            ServesEmbeddings = servesEmbeddings,
            IsAvailable = true,
            SizeBytes = sizeBytes,
            ModifiedAt = modifiedAt ?? DateTimeOffset.UnixEpoch,
            RevisionFingerprint = revisionFingerprint,
            MaxContextTokens = null,
            Capabilities = []
        };
    }
}
