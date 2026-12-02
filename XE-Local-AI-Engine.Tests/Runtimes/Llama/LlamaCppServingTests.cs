namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class LlamaCppServingTests
{
    // A rescanned legacy file with a space in its stem, and an import whose base is "rt": both are valid registry keys.
    private const string SpacedKey = "my model-Q4_K_M:Q4_K_M";
    private const string RtBaseKey = "rt:Q4_K_M";
    private const string HubKey = "unsloth/Qwen3.5-9B-GGUF:Q4_K_M";

    [Test]
    public async Task ListOfferableAsync_ListsEveryAvailableKeyByItsRoutingId()
    {
        var store = StoreWith(Model(SpacedKey), Model(RtBaseKey), Model(HubKey), Model("gone:Q4_K_M") with
        {
            IsAvailable = false
        });
        var serving = new LlamaCppServing(Provider(store));

        var listed = await serving.ListOfferableAsync(CancellationToken.None);

        AssertEx.Equal($"rt:llamacpp/{SpacedKey}|rt:llamacpp/{RtBaseKey}|rt:llamacpp/{HubKey}",
            string.Join('|', listed.Select(static model => model.ModelName)));
        string[] keys = [SpacedKey, RtBaseKey, HubKey];
        for (var index = 0; index < keys.Length; index++)
        {
            AssertEx.True(RuntimeModelId.TryParse(listed[index].ModelName, out var runtimeId, out var artifactKey),
                $"'{listed[index].ModelName}' must parse as a routing id.");
            AssertEx.Equal(RuntimeIds.LlamaCpp, runtimeId);
            AssertEx.Equal(keys[index], artifactKey);
            AssertEx.Equal(EngineRuntimeModelProvider.Name, listed[index].ProviderName);
            AssertEx.Equal(RuntimeIds.LlamaCpp, listed[index].RuntimeId);
            AssertEx.Equal(keys[index], listed[index].ArtifactKey);
            AssertEx.True(listed[index].ServesEmbeddings);
        }
    }

    [Test]
    public async Task GetBehaviourAsync_ReadsTheInstalledDescriptorByItsExactKey()
    {
        var store = StoreWith(Model(RtBaseKey) with
        {
            MaxContextTokens = 32768,
            IsToolCapable = true,
            IsReasoningCapable = true,
            IsMultimodalCapable = true,
            ReasoningBudgetEnforceable = false
        });
        var serving = new LlamaCppServing(Provider(store));

        var behaviour = AssertEx.NotNull(await serving.GetBehaviourAsync(RtBaseKey, CancellationToken.None));

        AssertEx.Equal(32768, behaviour.MaxContextTokens);
        AssertEx.True(behaviour.Tools);
        AssertEx.True(behaviour.Vision);
        AssertEx.True(behaviour.Reasoning);
        AssertEx.False(behaviour.NativeReasoning);
        AssertEx.True(behaviour.ThinkingSwitch);
        AssertEx.False(behaviour.ReasoningBudgetEnforceable);
        AssertEx.True(behaviour.ServesEmbeddings);
        AssertEx.True(behaviour.Offerable);
        AssertEx.Null(behaviour.NotOfferableReason);
    }

    [Test]
    public async Task GetBehaviourAsync_ForANativeReasoningModel_ReportsReasoningWithoutAThinkingSwitch()
    {
        var store = StoreWith(Model(HubKey) with
        {
            IsNativeReasoningCapable = true
        });
        var serving = new LlamaCppServing(Provider(store));

        var behaviour = AssertEx.NotNull(await serving.GetBehaviourAsync(HubKey, CancellationToken.None));

        AssertEx.True(behaviour.Reasoning);
        AssertEx.True(behaviour.NativeReasoning);
        AssertEx.False(behaviour.ThinkingSwitch);
    }

    [Test]
    public async Task GetBehaviourAsync_ForAnUnavailableModel_IsNotOfferableWithAReason()
    {
        var store = StoreWith(Model(HubKey) with
        {
            IsAvailable = false
        });
        var serving = new LlamaCppServing(Provider(store));

        var behaviour = AssertEx.NotNull(await serving.GetBehaviourAsync(HubKey, CancellationToken.None));

        AssertEx.False(behaviour.Offerable);
        AssertEx.NotNullOrEmpty(behaviour.NotOfferableReason);
    }

    [Test]
    [Arguments("rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M")]
    [Arguments("other:Q4_K_M")]
    public async Task GetBehaviourAsync_ForAKeyTheRegistryDoesNotHold_ReturnsNull(string artifactKey)
    {
        var serving = new LlamaCppServing(Provider(StoreWith(Model(HubKey))));

        AssertEx.Null(await serving.GetBehaviourAsync(artifactKey, CancellationToken.None));
    }

    [Test]
    public async Task GetBehaviourAsync_ForACaseVariantKey_ReadsTheDescriptor_AsTheGgufCapabilityPathDoesToday()
    {
        var serving = new LlamaCppServing(Provider(StoreWith(Model(HubKey) with
        {
            IsToolCapable = true
        })));

        var behaviour = AssertEx.NotNull(await serving.GetBehaviourAsync("unsloth/qwen3.5-9b-gguf:Q4_K_M", CancellationToken.None));

        AssertEx.True(behaviour.Tools);
    }

    [Test]
    public async Task DeleteAsync_IsRefused_BecauseOnlyTheJournaledDeletionRemovesAGguf()
    {
        var store = StoreWith(Model(SpacedKey));
        var serving = new LlamaCppServing(Provider(store));

        await AssertEx.ThrowsAsync<NotSupportedException>(() => serving.DeleteAsync(SpacedKey, CancellationToken.None));

        await store.DidNotReceive().DeleteModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task WarmAsync_EnsuresTheChatProcessOfTheArtifactKeyWithTheIntent()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        var serving = new LlamaCppServing(new LlamaServerLocalModelProvider(supervisor, StoreWith(Model(RtBaseKey)), TimeProvider.System));

        await serving.WarmAsync(RtBaseKey, ModelResidencyIntent.Background, CancellationToken.None);

        await supervisor.Received(1).EnsureRunningAsync(RtBaseKey, ModelRole.Chat, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AcquireTurnLeaseAsync_ReturnsNull_AsTheDescriptorNeedsNoTurnLease()
    {
        var serving = new LlamaCppServing(Provider(StoreWith(Model(HubKey))));

        AssertEx.False(new LlamaCppRuntime().Descriptor.RequiresTurnLease);
        AssertEx.Null(await serving.AcquireTurnLeaseAsync(HubKey, CancellationToken.None));
    }

    [Test]
    public async Task CreateEmbeddingGenerator_ThroughTheEngine_KeepsABackgroundSelectionsResidencyIntent()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.EnsureRunningAsync(HubKey, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                  .Returns(Task.FromException<LlamaServerEndpoint>(new InvalidOperationException("ensure reached")));
        var provider = new LlamaServerLocalModelProvider(supervisor, StoreWith(Model(HubKey)), TimeProvider.System);
        var engine = new EngineRuntimeModelProvider(new InferenceRuntimeRegistry([new LlamaCppRuntime(), new LlamaCppServing(provider)]),
            TimeProvider.System,
            NullLogger<EngineRuntimeModelProvider>.Instance);

        using var generator = engine.CreateEmbeddingGenerator(new LocalModelSelection
        {
            ModelName = RuntimeModelId.Format(RuntimeIds.LlamaCpp, HubKey),
            ProviderName = EngineRuntimeModelProvider.Name,
            ResidencyIntent = ModelResidencyIntent.Background
        });
        var failure = await AssertEx.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(["text"]));

        AssertEx.Equal("ensure reached", failure.Message);
        await supervisor.Received(1).EnsureRunningAsync(HubKey, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
        await supervisor.DidNotReceive().EnsureRunningAsync(HubKey, ModelRole.Embedding, Arg.Any<CancellationToken>());
    }

    private static LlamaServerLocalModelProvider Provider(IGgufModelStore store)
    {
        return new LlamaServerLocalModelProvider(Substitute.For<ILlamaServerProcessSupervisor>(), store, TimeProvider.System);
    }

    private static IGgufModelStore StoreWith(params LocalModelDescriptor[] models)
    {
        var store = Substitute.For<IGgufModelStore>();
        store.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<LocalModelDescriptor>>(models));
        return store;
    }

    private static LocalModelDescriptor Model(string key)
    {
        return new LocalModelDescriptor
        {
            ModelName = key,
            ProviderName = RuntimeIds.LlamaCpp,
            IsAvailable = true,
            SizeBytes = 1,
            ModifiedAt = null,
            MaxContextTokens = null
        };
    }
}
