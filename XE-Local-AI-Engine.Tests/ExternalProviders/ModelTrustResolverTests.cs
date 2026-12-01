namespace XE_Local_AI_Engine.Tests.ExternalProviders;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The tri-state trust resolver every policy gate consults. Its whole reason to exist is the third state: an
///     <c>ext:</c> id that could not be resolved must gate exactly like a cloud model, never like a local one.
/// </summary>
/// <remarks>
///     The failure this closes is structural. An unrecognized model id falls through the cloud selection by design (the
///     orphan guard that keeps external ids routing locally), so every one of the three existing cloud checks would
///     have classified a declared-CLOUD external model as node-local — and handed it the workspace, the knowledge
///     base, custom tools and <c>run_python</c>.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class ModelTrustResolverTests
{
    private static readonly ExternalProviderCloudGrants GrantedCloud = new()
    {
        McpTools = true,
        SubAgents = true
    };

    // Every kind of id that must answer None: a Local connection with hand-edited grants, a deleted connection, a
    // malformed id, a case-variant scheme, Azure, Codex, a node-local model, and no model.
    private static readonly string?[] GrantlessIds =
    [
        "ext:local-box/qwen3",
        "ext:gone/qwen3",
        "ext:not-an-id",
        "EXT:cloud-box/qwen3",
        "azure-gpt",
        "gpt-5.6-sol",
        "qwen3-27b.gguf",
        null
    ];

    [Test]
    public async Task ResolveAsync_ForADeclaredLocalExternalModel_IsLocal()
    {
        var resolver = Build(out _, ExternalProviderLocality.Local);

        AssertEx.Equal(ModelTrustLocality.Local, await resolver.ResolveAsync(ExternalProviderTestData.ModelId));
    }

    [Test]
    public async Task ResolveAsync_ForADeclaredCloudExternalModel_IsCloud()
    {
        var resolver = Build(out _, ExternalProviderLocality.Cloud);

        AssertEx.Equal(ModelTrustLocality.Cloud, await resolver.ResolveAsync(ExternalProviderTestData.ModelId));
    }

    [Test]
    public async Task ResolveAsync_ForAnUnregisteredExternalModel_IsUnresolved()
    {
        var resolver = Build(out _, ExternalProviderLocality.Local);

        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("ext:deleted-box/qwen3"));
    }

    [Test]
    public async Task ResolveAsync_ForAMalformedExternalId_IsUnresolved()
    {
        var resolver = Build(out _, ExternalProviderLocality.Local);

        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("ext:not-an-id"));
    }

    [Test]
    public async Task ResolveAsync_WhenTheRegistryThrows_IsUnresolvedRatherThanPropagating()
    {
        var registry = Substitute.For<IExternalProviderRegistry>();
        _ = registry.FindRegistrationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns<Task<ExternalProviderModelRegistration?>>(_ => throw new IOException("the store is unreadable"));
        var resolver = new ModelTrustResolver(registry,
            Substitute.For<IExternalProviderRegistryCache>(),
            Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        // The gates that call this have to reach a decision; a corrupt store earns "withhold", not an exception on the
        // chat path.
        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync(ExternalProviderTestData.ModelId));
    }

    [Test]
    public async Task ResolveAsync_ForACaseVariantOfTheExternalScheme_IsUnresolvedRatherThanLocal()
    {
        var resolver = Build(out var cloudFactory, ExternalProviderLocality.Local);
        _ = cloudFactory.IsCloudProviderSelected(Arg.Any<string>()).Returns(false);

        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("EXT:lan-box/qwen3"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, resolver.Classify("Ext:lan-box/qwen3"));
    }

    [Test]
    public async Task ResolveAsync_ForANonExternalId_DelegatesToTheCloudSelection()
    {
        var resolver = Build(out var cloudFactory, ExternalProviderLocality.Local);
        _ = cloudFactory.IsCloudProviderSelected("gpt-5.6-terra").Returns(true);
        _ = cloudFactory.IsCloudProviderSelected("qwen3-27b.gguf").Returns(false);

        AssertEx.Equal(ModelTrustLocality.Cloud, await resolver.ResolveAsync("gpt-5.6-terra"));
        // A bare name the cloud does not claim names nothing the node serves: it is a stale id, never local.
        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("qwen3-27b.gguf"));
    }

    [Test]
    public async Task ResolveAsync_ForARuntimeReservedId_IsLocalOnlyForAWellFormedIdOfARegisteredRuntime()
    {
        var resolver = Build(out var cloudFactory, ExternalProviderLocality.Local);
        // Even a cloud selection claiming the name never makes a runtime-reserved id cloud: the reserved prefix is classified first.
        _ = cloudFactory.IsCloudProviderSelected(Arg.Any<string>()).Returns(true);

        AssertEx.Equal(ModelTrustLocality.Local, await resolver.ResolveAsync("rt:llamacpp/qwen3-27b.gguf"));
        AssertEx.Equal(ModelTrustLocality.Local, resolver.Classify("rt:llamacpp/qwen3-27b.gguf"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("rt:unknown/qwen3-27b.gguf"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("RT:llamacpp/qwen3-27b.gguf"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, resolver.Classify("RT:llamacpp/qwen3-27b.gguf"));
    }

    [Test]
    public async Task ResolveAsync_ForACodexIdWithNoSession_IsCloud()
    {
        var resolver = Build(out var cloudFactory, ExternalProviderLocality.Local);
        _ = cloudFactory.IsCloudProviderSelected("gpt-5.6-sol").Returns(false);

        // No session means the factory would route it local, to a runtime that does not have it. Trust is not routing:
        // the id names a cloud model, so every gate treats it as one.
        AssertEx.Equal(ModelTrustLocality.Cloud, await resolver.ResolveAsync("gpt-5.6-sol"));
        AssertEx.Equal(ModelTrustLocality.Cloud, resolver.Classify("gpt-5.6-sol"));
    }

    [Test]
    public async Task ResolveAsync_WhenTheRoutingSnapshotThrows_IsUnresolved()
    {
        var resolver = Build(out var cloudFactory, ExternalProviderLocality.Local);
        _ = cloudFactory.IsCloudProviderSelected("azure-gpt").Returns(_ => throw new InvalidOperationException("credential store unavailable"));

        AssertEx.Equal(ModelTrustLocality.Unresolved, await resolver.ResolveAsync("azure-gpt"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, resolver.Classify("azure-gpt"));
    }

    [Test]
    public async Task Classify_AgreesWithResolveAsync_ForEveryKindOfId()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(ExternalProviderRegistryTests.Connection("local-box", ["qwen3"]),
            ExternalProviderRegistryTests.Connection("cloud-box", ["qwen3"], locality: ExternalProviderLocality.Cloud)));
        await registry.PrimeAsync();
        var cloudFactory = Substitute.For<IActiveCloudChatClientFactory>();
        _ = cloudFactory.IsCloudProviderSelected("azure-gpt").Returns(true);
        var resolver = new ModelTrustResolver(registry, registry, cloudFactory, FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        // One gates the send, the other the tools offered to that same send: they must never disagree.
        foreach (var modelId in new[]
                 {
                     "qwen3-27b.gguf",
                     "azure-gpt",
                     "gpt-5.6-sol",
                     "ext:local-box/qwen3",
                     "ext:cloud-box/qwen3",
                     "ext:gone/qwen3",
                     null
                 })
        {
            AssertEx.Equal(await resolver.ResolveAsync(modelId), resolver.Classify(modelId), $"'{modelId}'");
        }
    }

    [Test]
    public void Classify_WithAColdCache_IsUnresolvedForAnExternalId()
    {
        var registryCache = Substitute.For<IExternalProviderRegistryCache>();
        _ = registryCache.TryClassifyCached(Arg.Any<string>(), out Arg.Any<ExternalProviderModelRegistration?>()).Returns(false);
        var resolver = new ModelTrustResolver(new FakeExternalProviderRegistry(),
            registryCache,
            Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        AssertEx.Equal(ModelTrustLocality.Unresolved, resolver.Classify(ExternalProviderTestData.ModelId));
    }

    [Test]
    public async Task ResolveAsync_WithNoModel_IsLocal()
    {
        var resolver = Build(out _, ExternalProviderLocality.Local);

        // A model-less turn has no egress to gate; reporting cloud here would withhold tools from every turn that has
        // not selected a model yet.
        AssertEx.Equal(ModelTrustLocality.Local, await resolver.ResolveAsync(null));
        AssertEx.Equal(ModelTrustLocality.Local, await resolver.ResolveAsync("   "));
    }

    [Test]
    public async Task TryResolveExternalAsync_ReturnsTheDeclarationsForAnExternalIdOnly()
    {
        var resolver = Build(out _, ExternalProviderLocality.Local);

        AssertEx.Equal(ExternalProviderTestData.WireId,
            AssertEx.NotNull(await resolver.FindExternalAsync(ExternalProviderTestData.ModelId)).Model.WireId);
        AssertEx.Null(await resolver.FindExternalAsync("qwen3-27b.gguf"));
    }

    [Test]
    public void ClassifyExternalCached_ForANonExternalId_DeclinesToAnswer()
    {
        var resolver = Build(out _, ExternalProviderLocality.Local);

        // Null is "not my question" — the caller's own cloud flag decides. Distinct from every other answer, which is
        // a concrete locality the caller can act on without a second lookup.
        AssertEx.Null(resolver.ClassifyExternalCached("qwen3-27b.gguf"));
    }

    [Test]
    public void ClassifyExternalCached_WithAColdCache_IsUnresolved()
    {
        var registryCache = Substitute.For<IExternalProviderRegistryCache>();
        _ = registryCache.TryClassifyCached(Arg.Any<string>(), out Arg.Any<ExternalProviderModelRegistration?>()).Returns(false);
        var resolver = new ModelTrustResolver(new FakeExternalProviderRegistry(),
            registryCache,
            Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        // The pre-boot window. Withholding is the only safe answer, and the startup reconciliation pass primes the
        // snapshot so it is the only window in which this fires.
        AssertEx.Equal(ModelTrustLocality.Unresolved, resolver.ClassifyExternalCached(ExternalProviderTestData.ModelId));
    }

    [Test]
    public async Task ClassifyExternalCached_AfterPriming_MatchesTheAsyncAnswer()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(ExternalProviderRegistryTests.Connection("local-box", ["qwen3"]),
            ExternalProviderRegistryTests.Connection("cloud-box", ["qwen3"], locality: ExternalProviderLocality.Cloud)));
        await registry.PrimeAsync();
        var resolver = new ModelTrustResolver(registry, registry, Substitute.For<IActiveCloudChatClientFactory>(), FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        AssertEx.Equal(ModelTrustLocality.Local, resolver.ClassifyExternalCached("ext:local-box/qwen3"));
        AssertEx.Equal(ModelTrustLocality.Cloud, resolver.ClassifyExternalCached("ext:cloud-box/qwen3"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, resolver.ClassifyExternalCached("ext:gone/qwen3"));

        // The two paths must never disagree: one gates the send, the other gates the tools offered to that same send.
        AssertEx.Equal(await resolver.ResolveAsync("ext:local-box/qwen3"), resolver.ClassifyExternalCached("ext:local-box/qwen3")!.Value);
        AssertEx.Equal(await resolver.ResolveAsync("ext:cloud-box/qwen3"), resolver.ClassifyExternalCached("ext:cloud-box/qwen3")!.Value);
    }

    [Test]
    public async Task ResolveCloudGrantsAsync_AnswersOnlyForACloudExternalConnection()
    {
        var resolver = await BuildPrimedAsync();

        AssertEx.Equal(GrantedCloud, await resolver.ResolveCloudGrantsAsync("ext:cloud-box/qwen3"));
        foreach (var modelId in GrantlessIds)
        {
            AssertEx.Equal(ExternalProviderCloudGrants.None, await resolver.ResolveCloudGrantsAsync(modelId), $"'{modelId}'");
        }
    }

    [Test]
    public async Task ClassifyCloudGrants_AgreesWithResolveCloudGrantsAsync_ForEveryKindOfId()
    {
        var resolver = await BuildPrimedAsync();

        // One feeds the tool offer, the other the gates with an async boundary: they must never disagree.
        foreach (var modelId in GrantlessIds.Append("ext:cloud-box/qwen3"))
        {
            AssertEx.Equal(await resolver.ResolveCloudGrantsAsync(modelId), resolver.ClassifyCloudGrants(modelId), $"'{modelId}'");
        }
    }

    [Test]
    public void ClassifyCloudGrants_WithAColdCache_IsNone()
    {
        var registryCache = Substitute.For<IExternalProviderRegistryCache>();
        _ = registryCache.TryClassifyCached(Arg.Any<string>(), out Arg.Any<ExternalProviderModelRegistration?>()).Returns(false);
        var resolver = new ModelTrustResolver(new FakeExternalProviderRegistry(),
            registryCache,
            Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        AssertEx.Equal(ExternalProviderCloudGrants.None, resolver.ClassifyCloudGrants("ext:cloud-box/qwen3"));
    }

    [Test]
    public async Task ResolveCloudGrantsAsync_WhenTheRegistryThrows_IsNone()
    {
        var registry = Substitute.For<IExternalProviderRegistry>();
        _ = registry.FindRegistrationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns<Task<ExternalProviderModelRegistration?>>(_ => throw new IOException("the store is unreadable"));
        var resolver = new ModelTrustResolver(registry,
            Substitute.For<IExternalProviderRegistryCache>(),
            Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);

        AssertEx.Equal(ExternalProviderCloudGrants.None, await resolver.ResolveCloudGrantsAsync(ExternalProviderTestData.ModelId));
    }

    [Test]
    public async Task FakeModelTrustResolver_AnswersGrantsLikeTheRealResolver()
    {
        var real = await BuildPrimedAsync();
        var fake = new FakeModelTrustResolver().Register("cloud-box", "qwen3", ExternalProviderLocality.Cloud, cloudGrants: GrantedCloud)
                                               .Register("local-box", "qwen3", cloudGrants: GrantedCloud);

        // The fake stands in for the resolver in every gate test, so its grant rule must be the production one.
        foreach (var modelId in new[]
                 {
                     "ext:cloud-box/qwen3",
                     "ext:local-box/qwen3",
                     "ext:gone/qwen3",
                     "ext:not-an-id",
                     "gpt-5.6-sol",
                     "qwen3-27b.gguf",
                     null
                 })
        {
            var expected = await real.ResolveCloudGrantsAsync(modelId);
            AssertEx.Equal(expected, await fake.ResolveCloudGrantsAsync(modelId), $"'{modelId}'");
            AssertEx.Equal(expected, fake.ClassifyCloudGrants(modelId), $"'{modelId}'");
        }

        fake.CacheIsCold = true;
        AssertEx.Equal(ExternalProviderCloudGrants.None, fake.ClassifyCloudGrants("ext:cloud-box/qwen3"));
    }

    private static async Task<ModelTrustResolver> BuildPrimedAsync()
    {
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(ExternalProviderRegistryTests.Connection("local-box", ["qwen3"]) with
            {
                CloudGrants = GrantedCloud
            },
            ExternalProviderRegistryTests.Connection("cloud-box", ["qwen3"], locality: ExternalProviderLocality.Cloud) with
            {
                CloudGrants = GrantedCloud
            }));
        await registry.PrimeAsync();
        var cloudFactory = Substitute.For<IActiveCloudChatClientFactory>();
        _ = cloudFactory.IsCloudProviderSelected("azure-gpt").Returns(true);
        return new ModelTrustResolver(registry, registry, cloudFactory, FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);
    }

    private static ModelTrustResolver Build(out IActiveCloudChatClientFactory cloudFactory, ExternalProviderLocality locality)
    {
        var registry = new FakeExternalProviderRegistry().Add(ExternalProviderTestData.Connection(locality: locality),
            ExternalProviderTestData.Model());
        cloudFactory = Substitute.For<IActiveCloudChatClientFactory>();
        return new ModelTrustResolver(registry, Substitute.For<IExternalProviderRegistryCache>(), cloudFactory, FakeInferenceRuntime.Registry(), NullLogger<ModelTrustResolver>.Instance);
    }
}
