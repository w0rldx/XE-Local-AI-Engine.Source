namespace XE_Local_AI_Engine.Tests.Knowledge;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Knowledge.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

[Category(TestCategories.Unit)]
public sealed class KnowledgeModelPrewarmerTests
{
    private const string Reranker = "gpustack/bge-reranker-v2-m3-GGUF:Q4_K_M";
    private const string Embedder = "nomic-ai/nomic-embed-text-v1.5-GGUF:F16";

    private readonly ILlamaServerProcessSupervisor _supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
    private readonly ManualTimeProvider _time = new();

    [Test]
    public async Task StartWarm_RerankerAndLlamaCppEmbedderConfigured_EnsuresEachRoleOnce()
    {
        var prewarmer = CreatePrewarmer(Reranker);

        await prewarmer.StartWarm();

        await _supervisor.Received(1).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
        await _supervisor.Received(1).EnsureRunningAsync(Embedder, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
        AssertEx.Equal(2, _supervisor.ReceivedCalls().Count());
    }

    [Test]
    public async Task StartWarm_NoRerankerConfigured_WarmsOnlyTheEmbedder()
    {
        var prewarmer = CreatePrewarmer(rerankerModelName: string.Empty);

        await prewarmer.StartWarm();

        await _supervisor.Received(1).EnsureRunningAsync(Embedder, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
        await _supervisor.DidNotReceive().EnsureRunningAsync(Arg.Any<string>(), ModelRole.Reranker, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartWarm_EmbedderNotOnLlamaCpp_WarmsOnlyTheReranker()
    {
        var prewarmer = CreatePrewarmer(Reranker, embedderRuntimeId: "vllm");

        await prewarmer.StartWarm();

        await _supervisor.Received(1).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
        await _supervisor.DidNotReceive().EnsureRunningAsync(Arg.Any<string>(), ModelRole.Embedding, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartWarm_EmbedderNotConfidentlyResolved_IsNotWarmed()
    {
        var prewarmer = CreatePrewarmer(Reranker, embedderResolved: false);

        await prewarmer.StartWarm();

        await _supervisor.Received(1).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
        await _supervisor.DidNotReceive().EnsureRunningAsync(Arg.Any<string>(), ModelRole.Embedding, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RequestWarm_WhileAWarmIsInFlight_CoalescesAndNeverBlocksTheCaller()
    {
        var release = new TaskCompletionSource<LlamaServerEndpoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        _supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>()).Returns(release.Task);
        var prewarmer = CreatePrewarmer(Reranker, embedderRuntimeId: "vllm");

        // The supervisor never answers until released, yet every request returns at once with the same warm.
        var first = prewarmer.StartWarm();
        prewarmer.RequestWarm();
        var second = prewarmer.StartWarm();

        AssertEx.False(first.IsCompleted);
        AssertEx.True(ReferenceEquals(first, second));
        await AssertEx.EventuallyAsync(() => _supervisor.ReceivedCalls().Any(), TimeSpan.FromSeconds(5));

        release.SetResult(new LlamaServerEndpoint
        {
            ModelName = Reranker,
            Role = ModelRole.Reranker,
            BaseAddress = new Uri("http://127.0.0.1:1")
        });
        await first;
        await _supervisor.Received(1).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartWarm_AfterASuccessfulWarm_WarmsAgainWithoutCooldown()
    {
        var prewarmer = CreatePrewarmer(Reranker, embedderRuntimeId: "vllm");

        await prewarmer.StartWarm();
        await prewarmer.StartWarm();

        await _supervisor.Received(2).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartWarm_AfterARefusal_HonoursTheCooldownThenWarmsAgain()
    {
        _supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>())
                   .ThrowsAsync(new LlamaRuntimeException("Not enough memory to load the reranker."));
        var prewarmer = CreatePrewarmer(Reranker, embedderRuntimeId: "vllm");

        await prewarmer.StartWarm();
        _time.Advance(KnowledgeModelPrewarmer.RetryCooldown - TimeSpan.FromSeconds(1));
        await prewarmer.StartWarm();
        await _supervisor.Received(1).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromSeconds(1));
        await prewarmer.StartWarm();
        await _supervisor.Received(2).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartWarm_WhenTheRerankerSettingCannotBeRead_StillWarmsTheEmbedderAndCoolsDown()
    {
        var runtimeSettings = Substitute.For<INodeRuntimeSettings>();
        runtimeSettings.GetRerankerModelNameAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("settings file locked"));
        var prewarmer = CreatePrewarmer(Reranker, runtimeSettings: runtimeSettings);

        await prewarmer.StartWarm();
        _time.Advance(KnowledgeModelPrewarmer.RetryCooldown - TimeSpan.FromSeconds(1));
        await prewarmer.StartWarm();

        await _supervisor.Received(1).EnsureRunningAsync(Embedder, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
        await _supervisor.DidNotReceive().EnsureRunningAsync(Arg.Any<string>(), ModelRole.Reranker, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartWarm_WhenTheOperatorEjectedTheEmbedder_LogsNoWarningAndSetsNoCooldown()
    {
        _supervisor.EnsureRunningAsync(Embedder, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                   .ThrowsAsync(new OperatorEjectedException("The model was ejected by the operator."));
        var logger = new RecordingLogger<KnowledgeModelPrewarmer>();
        var prewarmer = CreatePrewarmer(rerankerModelName: string.Empty, logger: logger);

        await prewarmer.StartWarm();
        await prewarmer.StartWarm();

        await _supervisor.Received(2).EnsureRunningAsync(Embedder, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>());
        AssertEx.False(logger.Entries.Any(entry => entry.Level >= LogLevel.Warning), "An eject the operator asked for is not a failed warm.");
        AssertEx.True(logger.HasEntry(LogLevel.Debug, "the operator ejected it"));
    }

    [Test]
    public async Task StartWarm_WhenTheRerankerFailsBesideAVetoedEmbedder_KeepsTheRerankerCooldown()
    {
        _supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>())
                   .ThrowsAsync(new LlamaRuntimeException("Not enough memory to load the reranker."));
        _supervisor.EnsureRunningAsync(Embedder, ModelRole.Embedding, ModelResidencyIntent.Background, Arg.Any<CancellationToken>())
                   .ThrowsAsync(new OperatorEjectedException("The model was ejected by the operator."));
        var prewarmer = CreatePrewarmer(Reranker);

        await prewarmer.StartWarm();
        await prewarmer.StartWarm();

        await _supervisor.Received(1).EnsureRunningAsync(Reranker, ModelRole.Reranker, Arg.Any<CancellationToken>());
        await _supervisor.DidNotReceive().EnsureRunningAsync(Arg.Any<string>(), ModelRole.Reranker, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>());
    }

    private KnowledgeModelPrewarmer CreatePrewarmer(string rerankerModelName,
        string embedderRuntimeId = "llamacpp",
        bool embedderResolved = true,
        INodeRuntimeSettings? runtimeSettings = null,
        ILogger<KnowledgeModelPrewarmer>? logger = null)
    {
        var provider = Substitute.For<ILocalModelProvider>();
        var providerResolver = Substitute.For<ILocalModelProviderResolver>();
        providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name).Returns(provider);

        var embeddingModelResolver = Substitute.For<IEmbeddingModelResolver>();
        embeddingModelResolver.ResolveAsync(provider, Arg.Any<CancellationToken>())
                              .Returns(new EmbeddingModelResolution
                              {
                                  RoutingModelId = $"rt:{embedderRuntimeId}/{(embedderResolved ? Embedder : "nomic-embed-text")}",
                                  ArtifactKey = embedderResolved ? Embedder : "nomic-embed-text",
                                  IsConfident = embedderResolved
                              });

        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);

        return new KnowledgeModelPrewarmer(_supervisor,
            providerResolver,
            embeddingModelResolver,
            Options.Create(new KnowledgeBaseOptions()),
            // The reranker comes from the live node setting only, so a Node Settings edit reaches the next warm.
            runtimeSettings ?? new StubNodeRuntimeSettings().WithRerankerModelName(rerankerModelName).Build(),
            lifetime,
            _time,
            logger ?? NullLogger<KnowledgeModelPrewarmer>.Instance);
    }
}
