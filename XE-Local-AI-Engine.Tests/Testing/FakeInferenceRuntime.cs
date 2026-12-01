namespace XE_Local_AI_Engine.Tests.Testing;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>An in-memory runtime implementing the descriptor and serving facets, for tests of code that consumes runtimes.</summary>
/// <remarks>
///     Models are keyed by artifact key, ordinally, as a runtime store compares them. Lifecycle calls are recorded in
///     call order. A chat client comes from <see cref="ChatClientFactory" />; opening one without it throws, so a test
///     never sends to a client it did not set up.
/// </remarks>
public sealed class FakeInferenceRuntime : IInferenceRuntime, IRuntimeServing
{
    public FakeInferenceRuntime(string runtimeId)
    {
        RuntimeId = runtimeId;
        Descriptor = new RuntimeDescriptor
        {
            RuntimeId = runtimeId,
            DisplayName = runtimeId,
            Formats = [RuntimeArtifactFormat.Gguf],
            Residency = RuntimeResidencyClass.FitEstimatedPool,
            RequiresTurnLease = false,
            Verification = RuntimeVerificationPolicy.OptionalBadge
        };
        Health = new ModelProviderHealth
        {
            ProviderName = runtimeId,
            IsHealthy = true,
            ObservedAt = DateTimeOffset.UnixEpoch,
            Diagnostics = []
        };
    }

    public string RuntimeId { get; }

    public RuntimeDescriptor Descriptor { get; init; }

    /// <summary>The behaviour of each model the runtime holds, by artifact key.</summary>
    public Dictionary<string, RuntimeModelBehaviour> Models { get; } = new(StringComparer.Ordinal);

    /// <summary>Answers the behaviour query for a key <see cref="Models" /> does not hold; <see langword="null" /> = not held.</summary>
    public Func<string, Task<RuntimeModelBehaviour?>>? BehaviourFallback { get; init; }

    /// <summary>What <see cref="ListOfferableAsync" /> returns.</summary>
    public List<LocalModelDescriptor> Offerable { get; } = [];

    /// <summary>When set, <see cref="ListOfferableAsync" /> fails with it: a runtime whose listing is down.</summary>
    public Exception? ListingFailure { get; init; }

    /// <summary>What <see cref="GetRuntimeInfoAsync" /> returns, by artifact key.</summary>
    public Dictionary<string, LocalModelRuntimeInfo> RuntimeInfos { get; } = new(StringComparer.Ordinal);

    public ModelProviderHealth Health { get; set; }

    /// <summary>When set, <see cref="CheckHealthAsync" /> fails with it: a runtime whose health probe throws.</summary>
    public Exception? HealthFailure { get; init; }

    public Func<string, ModelResidencyIntent, IChatClient>? ChatClientFactory { get; init; }

    public Func<string, IEmbeddingGenerator<string, Embedding<float>>?> EmbeddingGeneratorFactory { get; init; } = static _ => null;

    public Func<string, IManagedExternalLease?> TurnLeaseFactory { get; init; } = static _ => null;

    public List<string> OpenedChatClients { get; } = [];

    public List<string> Warmed { get; } = [];

    public List<string> Unloaded { get; } = [];

    public List<string> Deleted { get; } = [];

    public IChatClient OpenChatClient(string artifactKey, ModelResidencyIntent intent)
    {
        var factory = ChatClientFactory
                      ?? throw new InvalidOperationException($"{nameof(FakeInferenceRuntime)} '{RuntimeId}' has no {nameof(ChatClientFactory)}.");
        OpenedChatClients.Add(artifactKey);
        return factory(artifactKey, intent);
    }

    public IEmbeddingGenerator<string, Embedding<float>>? OpenEmbeddingGenerator(string artifactKey, ModelResidencyIntent intent)
    {
        return EmbeddingGeneratorFactory(artifactKey);
    }

    public Task<RuntimeModelBehaviour?> GetBehaviourAsync(string artifactKey, CancellationToken ct)
    {
        return Models.TryGetValue(artifactKey, out var behaviour) || BehaviourFallback is null
            ? Task.FromResult(behaviour)
            : BehaviourFallback(artifactKey);
    }

    /// <summary>A registry over <paramref name="runtimes" />, or over one llama.cpp fake that holds no model when none is given.</summary>
    public static InferenceRuntimeRegistry Registry(params FakeInferenceRuntime[] runtimes)
    {
        return new InferenceRuntimeRegistry(runtimes.Length == 0 ? [new FakeInferenceRuntime(RuntimeIds.LlamaCpp)] : runtimes);
    }

    /// <summary>A llama.cpp fake whose every model answers with the GGUF template capabilities <paramref name="gguf" /> reports.</summary>
    public static FakeInferenceRuntime LlamaFromGguf(IGgufModelCapabilityResolver gguf)
    {
        ArgumentNullException.ThrowIfNull(gguf);
        return new FakeInferenceRuntime(RuntimeIds.LlamaCpp)
        {
            BehaviourFallback = async key => await gguf.ResolveOrNullAsync(key) is { } capabilities
                ? Behaviour(capabilities.SupportsThinking, capabilities.SupportsTools, capabilities.SupportsVision, capabilities.ReasoningBudgetEnforceable)
                : null
        };
    }

    /// <summary>An offerable llama-style behaviour: switchable thinking when <paramref name="thinking" />, never native reasoning.</summary>
    public static RuntimeModelBehaviour Behaviour(bool thinking = false, bool tools = false, bool vision = false, bool budgetEnforceable = true)
    {
        return new RuntimeModelBehaviour
        {
            MaxContextTokens = null,
            Tools = tools,
            Vision = vision,
            Reasoning = thinking,
            NativeReasoning = false,
            ThinkingSwitch = thinking,
            ReasoningBudgetEnforceable = budgetEnforceable,
            ServesEmbeddings = true,
            Offerable = true
        };
    }

    public Task<IReadOnlyList<LocalModelDescriptor>> ListOfferableAsync(CancellationToken ct)
    {
        return ListingFailure is { } failure
            ? Task.FromException<IReadOnlyList<LocalModelDescriptor>>(failure)
            : Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([.. Offerable]);
    }

    public Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
    {
        return HealthFailure is { } failure ? Task.FromException<ModelProviderHealth>(failure) : Task.FromResult(Health);
    }

    public Task WarmAsync(string artifactKey, ModelResidencyIntent intent, CancellationToken ct)
    {
        Warmed.Add(artifactKey);
        return Task.CompletedTask;
    }

    public Task UnloadAsync(string artifactKey, CancellationToken ct)
    {
        Unloaded.Add(artifactKey);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string artifactKey, CancellationToken ct)
    {
        Deleted.Add(artifactKey);
        return Task.FromResult(Models.Remove(artifactKey));
    }

    public Task<LocalModelRuntimeInfo?> GetRuntimeInfoAsync(string artifactKey, CancellationToken ct)
    {
        return Task.FromResult(RuntimeInfos.GetValueOrDefault(artifactKey));
    }

    public ValueTask<IManagedExternalLease?> AcquireTurnLeaseAsync(string artifactKey, CancellationToken ct)
    {
        return ValueTask.FromResult(TurnLeaseFactory(artifactKey));
    }
}
