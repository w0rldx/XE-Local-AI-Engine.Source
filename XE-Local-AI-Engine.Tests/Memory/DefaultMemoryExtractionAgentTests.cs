namespace XE_Local_AI_Engine.Tests.Memory;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Memory;
using XE_Local_AI_Engine.Client.Services.Memory.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     The privacy gate for adaptive-memory extraction: the agent resolves a NODE-LOCAL provider via
///     <see cref="ILocalModelProviderResolver" /> and has no <see cref="IChatClient" /> dependency at all, so it never
///     runs on a shared cloud-capable client; it also disables cleanly without a model.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class DefaultMemoryExtractionAgentTests
{
    [Test]
    public async Task MemoryExtraction_NeverUsesCloudChatClient()
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ProviderName.Returns("llamacpp");

#pragma warning disable CA2000 // Ownership transfers to the agent, which disposes it via `using`; the test asserts IsDisposed.
        var nodeLocalClient = new EnvelopeChatClient("""
                                                     { "memories": [ { "behavior": "Prefer the shared helper.",
                                                       "scope": "procedural", "triggerCondition": null, "confidence": 0.9 } ] }
                                                     """);
#pragma warning restore CA2000
        provider.CreateChatClient(Arg.Any<LocalModelSelection>()).Returns(nodeLocalClient);
        resolver.ResolveProviderForModelAsync("rt:llamacpp/qwen3:8b", Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));

        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName("rt:llamacpp/qwen3:8b").Build(),
            Substitute.For<IModelTrustResolver>(),
            Scopes(Substitute.For<IModelCapabilityResolver>()),
            new TokenEstimatorCalibrationStore(),
            NullLogger<DefaultMemoryExtractionAgent>.Instance);

        var proposals = await agent.ProposeAsync(Run());

        // Routed through the node-local resolver, and the model ran on the node-local provider's client.
        await resolver.Received(1).ResolveProviderForModelAsync("rt:llamacpp/qwen3:8b", Arg.Any<CancellationToken>());
        provider.Received(1).CreateChatClient(Arg.Is<LocalModelSelection>(selection =>
            selection.ModelName == "rt:llamacpp/qwen3:8b" && selection.ProviderName == "llamacpp"));
        AssertEx.True(nodeLocalClient.WasCalled, "The extraction model must run on the node-local provider's client.");
        AssertEx.True(nodeLocalClient.IsDisposed, "The per-run node-local chat client must be disposed.");
        AssertEx.Equal(expected: 1, proposals.Count);
        AssertEx.Equal(MemoryScope.Procedural, proposals[0].Scope);
    }

    [Test]
    public async Task MemoryExtraction_LoadsItsModelAsBackgroundWork()
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ProviderName.Returns("llamacpp");
#pragma warning disable CA2000 // Ownership transfers to the agent, which disposes it via `using`.
        provider.CreateChatClient(Arg.Any<LocalModelSelection>()).Returns(new EnvelopeChatClient("""{ "memories": [] }"""));
#pragma warning restore CA2000
        resolver.ResolveProviderForModelAsync("rt:llamacpp/qwen3:8b", Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));
        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName("rt:llamacpp/qwen3:8b").Build(),
            Substitute.For<IModelTrustResolver>(),
            Scopes(Substitute.For<IModelCapabilityResolver>()),
            new TokenEstimatorCalibrationStore(),
            NullLogger<DefaultMemoryExtractionAgent>.Instance);

        await agent.ProposeAsync(Run());

        // A background load never unloads the model the user is chatting with.
        provider.Received(1).CreateChatClient(Arg.Is<LocalModelSelection>(selection => selection.ResidencyIntent == ModelResidencyIntent.Background));
    }

    [Test]
    public async Task MemoryExtraction_WhenNoModelConfigured_ResolvesNothingAndReturnsEmpty()
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName(string.Empty).Build(),
            Substitute.For<IModelTrustResolver>(),
            Scopes(Substitute.For<IModelCapabilityResolver>()),
            new TokenEstimatorCalibrationStore(),
            NullLogger<DefaultMemoryExtractionAgent>.Instance);

        var proposals = await agent.ProposeAsync(Run());

        AssertEx.Empty(proposals);
        // The disabled gate must short-circuit before any provider resolution (no node-local client constructed at all).
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task MemoryExtraction_WhenModelIsNotNodeLocal_SkipsWithoutResolvingAProvider()
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var trust = Substitute.For<IModelTrustResolver>();
        trust.ResolveAsync("gpt-5-codex", Arg.Any<CancellationToken>()).Returns(ModelTrustLocality.Cloud);
        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName("gpt-5-codex").Build(),
            trust,
            Scopes(Substitute.For<IModelCapabilityResolver>()),
            new TokenEstimatorCalibrationStore(),
            NullLogger<DefaultMemoryExtractionAgent>.Instance);

        var proposals = await agent.ProposeAsync(Run());

        AssertEx.Empty(proposals);
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task MemoryExtraction_WhenRunSucceeded_DropsFailureScopeCandidate()
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ProviderName.Returns("llamacpp");
        // The model mislabels a successful run as a failure lesson — the agent must drop it.
#pragma warning disable CA2000 // Ownership transfers to the agent, which disposes it via `using`.
        var nodeLocalClient = new EnvelopeChatClient("""
                                                     { "memories": [ { "behavior": "Avoid X.", "scope": "failure", "confidence": 0.7 } ] }
                                                     """);
#pragma warning restore CA2000
        provider.CreateChatClient(Arg.Any<LocalModelSelection>()).Returns(nodeLocalClient);
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));

        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName("rt:llamacpp/qwen3:8b").Build(),
            Substitute.For<IModelTrustResolver>(),
            Scopes(Substitute.For<IModelCapabilityResolver>()),
            new TokenEstimatorCalibrationStore(),
            NullLogger<DefaultMemoryExtractionAgent>.Instance);

        var proposals = await agent.ProposeAsync(Run(failed: false));

        AssertEx.Empty(proposals);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MemoryExtraction_CapsOutputAndTurnsThinkingOffOnAThinkingModel(bool supportsThinking)
    {
        // Uncapped with thinking on, one job decoded 64k tokens on the only slot while chat stalled. The marker is gated
        // like the summarizer's: never on a model that cannot think.
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var provider = Substitute.For<ILocalModelProvider>();
#pragma warning disable CA2000 // Ownership transfers to the agent, which disposes it via `using`.
        var nodeLocalClient = new EnvelopeChatClient("""{ "memories": [] }""");
#pragma warning restore CA2000
        provider.CreateChatClient(Arg.Any<LocalModelSelection>()).Returns(nodeLocalClient);
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));
        var capabilities = Substitute.For<IModelCapabilityResolver>();
        capabilities.ResolveAsync("rt:llamacpp/qwen3:8b", Arg.Any<CancellationToken>())
                    .Returns(new ModelCapabilitySnapshot(supportsThinking, SupportsTools: false, IsCloud: false));

        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName("rt:llamacpp/qwen3:8b").Build(),
            Substitute.For<IModelTrustResolver>(),
            Scopes(capabilities),
            new TokenEstimatorCalibrationStore(),
            NullLogger<DefaultMemoryExtractionAgent>.Instance);

        await agent.ProposeAsync(Run());

        var options = AssertEx.NotNull(nodeLocalClient.LastOptions);
        AssertEx.Equal(expected: 1024, options.MaxOutputTokens);
        var marker = options.AdditionalProperties?.TryGetValue(InvocationAgentFactory.LlamaDisableThinkingMarkerKey, out var raw) == true && raw is true;
        AssertEx.Equal(supportsThinking, marker);
    }

    [Test]
    public async Task MemoryExtraction_OnAOneCharacterPerTokenModel_FitsPromptAndOutputInTheBackgroundHeadroom()
    {
        // A CJK run calibrates near one character a token: the 12,000-character run bound alone would overrun the background slot's headroom.
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var provider = Substitute.For<ILocalModelProvider>();
#pragma warning disable CA2000 // Ownership transfers to the agent, which disposes it via `using`.
        var nodeLocalClient = new EnvelopeChatClient("""{ "memories": [] }""");
#pragma warning restore CA2000
        provider.CreateChatClient(Arg.Any<LocalModelSelection>()).Returns(nodeLocalClient);
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));
        var calibration = new TokenEstimatorCalibrationStore();
        calibration.SetDivisor("rt:llamacpp/qwen3:8b", 1);
        var agent = new DefaultMemoryExtractionAgent(resolver,
            Options.Create(new MemoryExtractionOptions()),
            StubNodeRuntimeSettings.Create().WithMemoryExtractionModelName("rt:llamacpp/qwen3:8b").Build(),
            Substitute.For<IModelTrustResolver>(),
            Scopes(Substitute.For<IModelCapabilityResolver>()),
            calibration,
            NullLogger<DefaultMemoryExtractionAgent>.Instance);
        var run = Run() with
        {
            UserTurns =
            [
                new MemoryExtractionTurn
                {
                    Content = new string('中', 6_000)
                }
            ],
            AssistantResponse = new string('文', 6_000)
        };

        await agent.ProposeAsync(run);

        var options = AssertEx.NotNull(nodeLocalClient.LastOptions);
        var promptChars = AssertEx.NotNull(nodeLocalClient.LastMessages).Sum(static message => message.Text.Length);
        AssertEx.True(promptChars + options.MaxOutputTokens <= LlamaServerChatSlots.BackgroundHeadroomTokens,
            $"prompt {promptChars} chars + output {options.MaxOutputTokens} tokens must fit the {LlamaServerChatSlots.BackgroundHeadroomTokens}-token headroom at one char a token.");
    }

    private static IServiceScopeFactory Scopes(IModelCapabilityResolver capabilities) =>
        new ServiceCollection().AddScoped(_ => capabilities).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    [Test]
    public void FitRunInput_LongRun_KeepsTheAnswerEndAndTheNewestTurnsWithinTheBudget()
    {
        // 20 turns of 1,000 characters and a 20,000-character answer: far over the budget the background slot's headroom allows.
        var run = Run(failed: true) with
        {
            UserTurns =
            [
                .. Enumerable.Range(0, 20).Select(static index => new MemoryExtractionTurn
                {
                    Content = $"turn-{index:D2}" + new string('u', 993)
                })
            ],
            AssistantResponse = "START" + new string('a', 19_990) + "END",
            Error = new string('e', 5_000)
        };

        var fitted = DefaultMemoryExtractionAgent.FitRunInput(run, DefaultMemoryExtractionAgent.MaxRunInputChars);
        var turns = fitted.UserTurns;
        var answer = fitted.Answer;
        var error = AssertEx.NotNull(fitted.Error);

        AssertEx.True(turns.Sum(static turn => turn.Length) + answer.Length + error.Length <= DefaultMemoryExtractionAgent.MaxRunInputChars,
            "the fitted run must stay inside the budget.");
        AssertEx.True(answer.EndsWith("END", StringComparison.Ordinal) && !answer.StartsWith("START", StringComparison.Ordinal), "the answer keeps its end.");
        AssertEx.True(turns[^1].StartsWith("turn-19", StringComparison.Ordinal), "the newest turn is kept whole and last.");
        AssertEx.False(turns.Any(static turn => turn.StartsWith("turn-00", StringComparison.Ordinal)), "the oldest turns go first.");
        AssertEx.True(error.Length < run.Error.Length, "the error is capped.");
    }

    private static MemoryExtractionRunInput Run(bool failed = false)
    {
        return new MemoryExtractionRunInput
        {
            AgentDefinitionId = Guid.NewGuid(),
            ConversationId = Guid.NewGuid(),
            AssistantMessageId = Guid.NewGuid(),
            UserTurns =
            [
                new MemoryExtractionTurn
                {
                    Content = "How do I add a feature?"
                }
            ],
            AssistantResponse = "Use the shared helper.",
            Failed = failed,
            Error = failed ? "tool-failed" : null,
            MemoryExcluded = false
        };
    }

    /// <summary>
    ///     A minimal node-local <see cref="IChatClient" /> stand-in returning a fixed JSON envelope so the agent's
    ///     <c>GetResponseAsync&lt;ExtractionEnvelope&gt;</c> parses a structured result without a live model.
    /// </summary>
    private sealed class EnvelopeChatClient : IChatClient
    {
        private readonly string _json;

        public EnvelopeChatClient(string json)
        {
            _json = json;
        }

        public bool WasCalled { get; private set; }

        public bool IsDisposed { get; private set; }

        public ChatOptions? LastOptions { get; private set; }

        public IReadOnlyList<ChatMessage>? LastMessages { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            WasCalled = true;
            LastOptions = options;
            LastMessages = [.. messages];
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _json)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Not exercised by these tests (the agent uses the non-streaming GetResponseAsync); an empty stream suffices.
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            return serviceType.IsInstanceOfType(this) && serviceKey is null ? this : null;
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }
}
