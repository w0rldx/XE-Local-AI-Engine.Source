namespace XE_Local_AI_Engine.Tests.GraphWorkflows;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using TUnit.Core.Interfaces;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A graph-workflow host whose agent lane can actually run. FIVE seams are replaced, and each one for the same
///     reason: a unit-test host has no installed GGUF model, no GPU and no model catalog, so nothing here could answer
///     these truthfully.
///     <list type="bullet">
///         <item><see cref="IInvocationRunner" /> ⇒ <see cref="FakeGraphWorkflowInvocation" />: there is no model to run a turn on.</item>
///         <item><see cref="ILocalDefaultChatModelResolver" /> ⇒ a fixed name: there is no installed GGUF to resolve one from.</item>
///         <item><see cref="IModelCapabilityResolver" /> ⇒ capabilities off the NAME: there is no catalog to look one up in.</item>
///         <item><see cref="ICapacityService" /> ⇒ admission off the NAME: there is no GPU whose free memory could decide.</item>
///         <item><see cref="IAgentDefinitionResolver" /> ⇒ a fixed runtime: resolving one needs the model and tool state above.</item>
///     </list>
///     The hub publisher is recorded rather than faked — a real one needs a hub connection — and everything else is the
///     real thing: the store, the dispatcher, the state machine, the package builder, and above all
///     <c>WorkerEventDispatcher</c> with its genuine one-slot invocation semaphore.
///     <para>
///         Name-driven rather than per-test configuration on purpose. The host is shared across a class and TUnit runs
///         its tests in parallel, so a substitute a test reconfigures is state its siblings would read; a fake that
///         answers off the name a test's own graph pins is state nobody shares. See
///         <see cref="GraphWorkflowModels" /> for the names and what each one means.
///     </para>
/// </summary>
public sealed class GraphWorkflowAgentHostFixture : IAsyncInitializer, IAsyncDisposable
{
    public TestServerWebAppFactory Factory { get; } = NewFactory();

    /// <summary>An agent host of this test's own, for a test that must not share the class's runner script.</summary>
    public static TestServerWebAppFactory NewFactory(params (string Key, string Value)[] configuration) =>
        NewFactory(configureServices: null, configuration);

    /// <summary>The same host with one more registration pass, run after every fake below so it may replace any of them.</summary>
    public static TestServerWebAppFactory NewFactory(Action<IServiceCollection>? configureServices, params (string Key, string Value)[] configuration) =>
        GraphWorkflowHostFixture.NewFactory(services =>
            {
                services.RemoveAll<IInvocationRunner>();
                services.AddSingleton<IInvocationRunner>(provider => new FakeGraphWorkflowInvocation(provider));

                services.RemoveAll<ILocalDefaultChatModelResolver>();
                services.AddSingleton<ILocalDefaultChatModelResolver, FakeGraphWorkflowLocalDefaultModel>();

                services.RemoveAll<IModelCapabilityResolver>();
                services.AddSingleton<IModelCapabilityResolver, FakeGraphWorkflowModelCapabilities>();

                services.RemoveAll<ICapacityService>();
                services.AddSingleton<ICapacityService, FakeGraphWorkflowCapacity>();

                services.RemoveAll<IAgentDefinitionResolver>();
                services.AddSingleton<IAgentDefinitionResolver, FakeGraphWorkflowAgentRuntime>();

                var ggufModels = Substitute.For<IGgufModelStore>();
                ggufModels.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
                services.RemoveAll<IGgufModelStore>();
                services.AddSingleton(ggufModels);

                // Locality off the name, the same marker the capability fake reads, so the two seams never disagree.
                var trust = Substitute.For<IModelTrustResolver>();
                trust.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(call => LocalityOf(call.ArgAt<string?>(0)));
                trust.Classify(Arg.Any<string?>()).Returns(call => LocalityOf(call.ArgAt<string?>(0)));
                trust.ResolveCloudGrantsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(call => GraphWorkflowModels.GrantsOf(call.ArgAt<string?>(0)));
                trust.ClassifyCloudGrants(Arg.Any<string?>()).Returns(call => GraphWorkflowModels.GrantsOf(call.ArgAt<string?>(0)));
                services.RemoveAll<IModelTrustResolver>();
                services.AddSingleton(trust);

                var providers = Substitute.For<ILocalModelProviderResolver>();
                providers.ResolveProviderNameForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                         .Returns(EngineRuntimeModelProvider.Name);
                services.RemoveAll<ILocalModelProviderResolver>();
                services.AddSingleton(providers);

                var classifications = Substitute.For<IModelClassificationStore>();
                classifications.GetByNameAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                               .Returns(call => new ModelClassificationRecord
                               {
                                   ModelName = call.ArgAt<string>(0),
                                   Digest = null,
                                   DetectedKind = ModelKind.Chat,
                                   DetectedCapabilitiesJson = null,
                                   OverrideKind = null,
                                   DetectedAtUtc = null,
                                   UpdatedAtUtc = 0
                               });
                services.RemoveAll<IModelClassificationStore>();
                services.AddSingleton(classifications);

                // The hub publisher, recorded. A ping is content-free, so what a test can ask of it is that one landed
                // for every committed change — which is what the E2E run asserts alongside its event log.
                services.RemoveAll<IGraphWorkflowEventPublisher>();
                services.AddSingleton<IGraphWorkflowEventPublisher, RecordingGraphWorkflowEventPublisher>();

                // The executor's own logger, so the stripped-offer warning is assertable rather than assumed.
                services.AddSingleton<RecordingLogger<GraphWorkflowInvocationExecutor>>();
                services.AddSingleton<ILogger<GraphWorkflowInvocationExecutor>>(provider => provider.GetRequiredService<RecordingLogger<GraphWorkflowInvocationExecutor>>());
                configureServices?.Invoke(services);
            },

            // The concurrency cap counts LIVE runs across the whole database, and a shared host is a shared database.
            // At the shipped default of four, a class's fifth concurrent run sits Pending behind its siblings rather
            // than because of anything the test did — and an agent test that never dispatches waits out its whole
            // budget. First in the list, so a caller may still pin it. It widens the agent LANE to 64 as well, which is
            // harmless: the node-wide invocation slot stays at one, and that is what the fan-out assertion observes.
            [("GraphWorkflows:MaxConcurrentRuns", "64"), .. configuration]);

    /// <summary>A registration pass that swaps in <paramref name="settings" />, for a private host whose node switches a test chooses.</summary>
    public static Action<IServiceCollection> WithRuntimeSettings(INodeRuntimeSettings settings) =>
        services =>
        {
            services.RemoveAll<INodeRuntimeSettings>();
            services.AddSingleton(settings);
        };

    private static ModelTrustLocality LocalityOf(string? model) =>
        (model ?? string.Empty).Contains(GraphWorkflowModels.CloudMarker, StringComparison.Ordinal) ? ModelTrustLocality.Cloud : ModelTrustLocality.Local;

    public Task InitializeAsync() =>
        Task.CompletedTask;

    public ValueTask DisposeAsync() =>
        Factory.DisposeAsync();
}

/// <summary>
///     The MARKERS this module's fakes answer off, and the one concrete name that carries none of them. A graph
///     pinning a model whose name contains a marker is choosing the world its node run wakes up in, which is what lets
///     one shared host serve tests that need different worlds — and lets a test that needs a reservation of its very
///     own simply invent a name.
/// </summary>
internal static class GraphWorkflowModels
{
    /// <summary>The node's local default: node-local, no thinking, no enforceable reasoning budget.</summary>
    public const string LocalDefault = "rt:llamacpp/graph-local-default";

    /// <summary>A name carrying this is cloud-hosted, refused before capacity unless the host lets cloud models run unattended.</summary>
    public const string CloudMarker = "cloud";

    private static readonly ConcurrentDictionary<string, ExternalProviderCloudGrants> Grants = new(StringComparer.Ordinal);

    /// <summary>Puts the cloud <paramref name="model" /> on a connection carrying <paramref name="grants" />. Invent a name per test: the host is shared.</summary>
    public static string Grant(string model, ExternalProviderCloudGrants grants)
    {
        Grants[model] = grants;
        return model;
    }

    /// <summary>The connection grants both host seams answer for <paramref name="model" />: what <see cref="Grant" /> registered for a cloud name, else none.</summary>
    public static ExternalProviderCloudGrants GrantsOf(string? model) =>
        model is not null && model.Contains(CloudMarker, StringComparison.Ordinal) && Grants.TryGetValue(model, out var grants)
            ? grants
            : ExternalProviderCloudGrants.None;

    /// <summary>A name carrying this advertises thinking AND an enforceable reasoning budget.</summary>
    public const string ThinkingMarker = "thinking";

    /// <summary>A name carrying this is more than this node can admit.</summary>
    public const string OvercommittedMarker = "overcommitted";

    /// <summary>A name carrying this reads images.</summary>
    public const string VisionMarker = "vision";

    /// <summary>A name carrying this cannot call tools.</summary>
    public const string NoToolsMarker = "notools";

    /// <summary>A name carrying this hands out a reservation whose release throws: a fault outside the turn's own catch.</summary>
    public const string FaultyReleaseMarker = "faultyrelease";
}

/// <summary>The node's local default, which a unit-test host has no installed GGUF to resolve.</summary>
internal sealed class FakeGraphWorkflowLocalDefaultModel : ILocalDefaultChatModelResolver
{
    public Task<string?> ResolveAsync(string? persistedDefault, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(GraphWorkflowModels.LocalDefault);
}

/// <summary>
///     Capabilities and locality read off the name. <see cref="GraphWorkflowModels.LocalDefault" /> deliberately reports
///     NEITHER thinking nor an enforceable budget: the package builder defaults both to <see langword="true" />, so a
///     package carrying false is proof the executor threaded them rather than letting the default stand.
/// </summary>
internal sealed class FakeGraphWorkflowModelCapabilities : IModelCapabilityResolver
{
    private readonly ConcurrentDictionary<string, GraphWorkflowCapabilityGate> _gates = new(StringComparer.Ordinal);

    /// <summary>Holds every resolve of <paramref name="model" /> until the gate opens: a turn parked BEFORE its attempt-time reads. Invent a name per test.</summary>
    public GraphWorkflowCapabilityGate Hold(string model) =>
        _gates.GetOrAdd(model, static _ => new GraphWorkflowCapabilityGate());

    public async Task<ModelCapabilitySnapshot> ResolveAsync(string? model, CancellationToken cancellationToken)
    {
        var name = model ?? string.Empty;
        if (_gates.TryGetValue(name, out var gate))
        {
            gate.Entered.TrySetResult();
            await gate.Released.Task.WaitAsync(cancellationToken);
        }

        var thinking = name.Contains(GraphWorkflowModels.ThinkingMarker, StringComparison.Ordinal);
        return new ModelCapabilitySnapshot(thinking, !name.Contains(GraphWorkflowModels.NoToolsMarker, StringComparison.Ordinal),
            name.Contains(GraphWorkflowModels.CloudMarker, StringComparison.Ordinal))
        {
            ReasoningBudgetEnforceable = thinking,
            SupportsVision = name.Contains(GraphWorkflowModels.VisionMarker, StringComparison.Ordinal),
            CloudGrants = GraphWorkflowModels.GrantsOf(name)
        };
    }
}

/// <summary>A capability resolve the test holds: <see cref="Entered" /> fires when a turn reaches it, <see cref="Released" /> lets it go on.</summary>
internal sealed class GraphWorkflowCapabilityGate
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
///     Admission, with every reservation it ever handed out kept by model name — which is how a test proves the lane
///     released one on a path that never got as far as a turn.
/// </summary>
internal sealed class FakeGraphWorkflowCapacity : ICapacityService
{
    /// <summary>The sanitized reason a reject carries. A node run failing for capacity must repeat it verbatim.</summary>
    public const string RejectionReason = "This node does not have enough free memory to load that model.";

    private readonly ConcurrentDictionary<string, ConcurrentQueue<GraphWorkflowReservation>> _reservations = new(StringComparer.Ordinal);

    /// <summary>Every reservation handed out for <paramref name="model" />, in order. A test that wants its own invents a name.</summary>
    public IReadOnlyList<GraphWorkflowReservation> ReservationsFor(string model) =>
        _reservations.TryGetValue(model, out var reservations) ? [.. reservations] : [];

    [SuppressMessage("Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Ownership transfers to the caller, exactly as the real capacity service's does: releasing the reservation "
                        + "on every terminal path is the contract under test, and disposing it here would assert nothing.")]
    public Task<CapacityDecision> DecideAsync(string modelName, ModelRole role, CancellationToken ct)
    {
        if ((modelName ?? string.Empty).Contains(GraphWorkflowModels.OvercommittedMarker, StringComparison.Ordinal))
        {
            return Task.FromResult(new CapacityDecision
            {
                Verdict = CapacityVerdict.RejectInsufficient,
                Reason = RejectionReason
            });
        }

        // One per CALL, not one per model: a test asserting that a path released its reservation is asking about the
        // turn it ran, and a shared instance would answer about somebody else's.
        var reservation = new GraphWorkflowReservation
        {
            ThrowsOnDispose = (modelName ?? string.Empty).Contains(GraphWorkflowModels.FaultyReleaseMarker, StringComparison.Ordinal)
        };
        _reservations.GetOrAdd(modelName!, static _ => new ConcurrentQueue<GraphWorkflowReservation>()).Enqueue(reservation);
        return Task.FromResult(new CapacityDecision
        {
            Verdict = CapacityVerdict.Allow,
            Reason = "Capacity available.",
            Reservation = reservation
        });
    }
}

/// <summary>A footprint reservation that records how many times it was released. A leaked one rejects later spawns.</summary>
internal sealed class GraphWorkflowReservation : IDisposable
{
    private int _disposals;

    public int Disposals => Volatile.Read(ref _disposals);

    public bool Disposed => Disposals > 0;

    public bool ThrowsOnDispose { get; init; }

    [SuppressMessage("Major Code Smell",
        "S3877:Exceptions should not be thrown from unexpected methods",
        Justification = "The throwing release IS the fault under test: it lands in the turn's finally, outside its catch.")]
    public void Dispose()
    {
        _ = Interlocked.Increment(ref _disposals);
        if (ThrowsOnDispose)
        {
            throw new InvalidOperationException("The reservation could not be released.");
        }
    }
}

/// <summary>
///     The agent's resolved runtime, with the arguments it was resolved WITH kept per active model — the only place a
///     test can see the <c>honorModelProfile</c> decision, which leaves no trace on the package.
///     <para>
///         A BOUND id only. A null id resolves to <see langword="null" /> here for the same reason it does in the real
///         resolver, so a test about a node that binds no agent sees the default-persona path rather than this fixture.
///     </para>
/// </summary>
internal sealed class FakeGraphWorkflowAgentRuntime : IAgentDefinitionResolver
{
    /// <summary>One approval-required tool and one without, so a stripped offer is visibly a strict subset.</summary>
    public const string ApprovalRequiredTool = "write_file";

    public const string OfferedTool = "read_file";

    private readonly ConcurrentQueue<GraphWorkflowResolveCall> _calls = new();

    public IReadOnlyList<GraphWorkflowResolveCall> Calls => [.. _calls];

    public GraphWorkflowResolveCall CallFor(string activeModelId) =>
        _calls.FirstOrDefault(call => string.Equals(call.ActiveModelId, activeModelId, StringComparison.Ordinal))
        ?? throw new AssertionException($"No agent runtime was resolved against model '{activeModelId}'.");

    public Task<ResolvedAgentRuntime?> ResolveAsync(Guid? agentDefinitionId,
        string? activeModelId,
        string? retrievalQuery = null,
        bool supportsTools = true,
        bool honorModelProfile = true,
        bool activeModelIsCloud = false,
        CancellationToken cancellationToken = default)
    {
        _calls.Enqueue(new GraphWorkflowResolveCall
        {
            AgentDefinitionId = agentDefinitionId,
            ActiveModelId = activeModelId,
            RetrievalQuery = retrievalQuery,
            SupportsTools = supportsTools,
            HonorModelProfile = honorModelProfile,
            ActiveModelIsCloud = activeModelIsCloud
        });

        // Null for a null binding, exactly as the real resolver answers it: that null is the "keep today's defaults"
        // signal, not a deleted agent. A fake that fabricated a runtime here made every agent node in this suite look
        // like a BOUND one, which is how a node binding no agent at all reached a live run unrunnable.
        if (agentDefinitionId is null)
        {
            return Task.FromResult<ResolvedAgentRuntime?>(null);
        }

        return Task.FromResult<ResolvedAgentRuntime?>(new ResolvedAgentRuntime("SCAFFOLD+PERSONA",
            [Tool(OfferedTool, requiresApproval: false), Tool(ApprovalRequiredTool, requiresApproval: true)],

            // The pin, suppressed exactly as the real resolver suppresses it. The executor must bind the effective
            // model regardless, so a test can tell the two apart.
            honorModelProfile ? activeModelId : null,
            "medium",
            AgentDefinitionVersion: 7,
            Guid.Empty,
            "Fake Agent",
            []));
    }

    // The record overload, which the graph-workflow executor does not use: delegate to the id overload so a caller that
    // ever adopts it is recorded in Calls exactly like an id resolve, rather than silently getting a different answer.
    public Task<ResolvedAgentRuntime?> ResolveAsync(AgentDefinitionRecord definition,
        string? activeModelId,
        string? retrievalQuery = null,
        bool supportsTools = true,
        bool honorModelProfile = true,
        bool activeModelIsCloud = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return ResolveAsync(definition.Id, activeModelId, retrievalQuery, supportsTools, honorModelProfile, activeModelIsCloud, cancellationToken);
    }

    private static AllowedToolDto Tool(string name, bool requiresApproval) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Location = ToolLocation.ClientLocal,
            RequiresApproval = requiresApproval
        };
}

/// <summary>One resolve, as the executor asked for it.</summary>
internal sealed class GraphWorkflowResolveCall
{
    public required Guid? AgentDefinitionId { get; init; }

    public required string? ActiveModelId { get; init; }

    public required string? RetrievalQuery { get; init; }

    public required bool SupportsTools { get; init; }

    public required bool HonorModelProfile { get; init; }

    public required bool ActiveModelIsCloud { get; init; }
}

/// <summary>Every ping the store announced, in the order the commits allocated their watermarks.</summary>
internal sealed class RecordingGraphWorkflowEventPublisher : IGraphWorkflowEventPublisher
{
    private readonly ConcurrentQueue<GraphWorkflowPing> _pings = new();

    public IReadOnlyList<GraphWorkflowPing> PingsFor(Guid runId) =>
        [.. _pings.Where(ping => ping.RunId == runId)];

    public Task PublishAsync(Guid runId, long sequence, GraphWorkflowChangeKind kind, CancellationToken cancellationToken = default)
    {
        _pings.Enqueue(new GraphWorkflowPing
        {
            RunId = runId,
            Sequence = sequence,
            Kind = kind
        });
        return Task.CompletedTask;
    }

    public Task PublishRunStatusAsync(Guid runId, GraphWorkflowRunStatus status, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class GraphWorkflowPing
{
    public required Guid RunId { get; init; }

    public required long Sequence { get; init; }

    public required GraphWorkflowChangeKind Kind { get; init; }
}
