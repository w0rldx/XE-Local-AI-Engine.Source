namespace XE_Local_AI_Engine.Tests.Invocation;

using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation.Dispatch;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation.Resilience;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using XE_Local_AI_Engine.Tests.Vllm;
using static InvocationRunnerTestSupport;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The turn-scoped lease on the managed vLLM server, over the real runner and coordinator and a fake gateway on its socket:
///     held for the turn, given back however it ends, shared with a same-model sub-agent, refused to another model.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class ManagedTurnLeaseTests
{
    private static readonly string EntryModelId = ManagedExternalTestData.ModelIdFor(VllmCoordinatorHarness.Entry.Id);

    private static readonly string OtherModelId = ManagedExternalTestData.ModelIdFor(VllmCoordinatorHarness.Other.Id);

    [Test]
    public async Task TheLease_IsHeldWhileTheTurnIsParkedPastTheIdleTimeout_AndGivenBackWhenItEnds()
    {
        await using var rig = await Rig.CreateAsync();
        var observed = new Observed();
        var runner = rig.Runner(CreateFactory(token => ParkedTurnAsync(rig, observed, token)));

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(EntryModelId).Build());

        // Between two rounds (a paused tool, an approval): the idle timer is disarmed and a GPU wait is refused.
        AssertEx.Equal(1, observed.LeasesWhileParked);
        AssertEx.False(observed.GpuWaitAdmittedWhileParked, "A busy managed server never yields to a GPU wait.");
        AssertEx.Empty(rig.Vllm.Supervisor.Stops);
        rig.AssertCompleted();
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
        AssertEx.Equal(VllmServerPhase.Ready, rig.Vllm.Coordinator.State.Phase);
        AssertEx.Equal(1, rig.Vllm.Supervisor.Starts.Count);
    }

    [Test]
    public async Task TheLease_IsGivenBack_WhenTheStreamFailsAfterItsFirstChunk()
    {
        await using var rig = await Rig.CreateAsync();
        var runner = rig.Runner(CreateFactory(_ => TokenThenThrowingUpdates()), NoRetryResilience());

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(EntryModelId).Build());

        await rig.Dispatcher.Received(1).ReportInvocationFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<FailureCategory>(), Arg.Any<bool>());
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
    }

    [Test]
    public async Task TheLease_IsGivenBack_WhenTheTurnIsCancelledMidStream()
    {
        await using var rig = await Rig.CreateAsync();
        using var cancel = new CancellationTokenSource();
        var leasesMidStream = -1;
        var runner = rig.Runner(CreateFactory(token => CancelledMidStreamAsync(rig, cancel, leases => leasesMidStream = leases, token)));

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(EntryModelId).Build(), cancellationToken: cancel.Token);

        AssertEx.Equal(1, leasesMidStream);
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
    }

    [Test]
    public async Task TheSwapRetry_GivesTheFastModelsLeaseBackFirst_SoTheOriginalModelCanStart()
    {
        await using var rig = await Rig.CreateAsync();
        var observed = new List<InvocationAgentDefinition>();
        using var stub = new StubReasoningEffortDispatcher(Decision(ReasoningTier.Fast, OtherModelId, "low", ReasoningDispatchReasons.ShortTurn));
        var runner = rig.Runner(CreateModelRoutedFactory(OtherModelId, observed), NoRetryResilience(), _ => stub);

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(EntryModelId).WithReasoningEffort("auto").AllowingAutoModelSwap().Build());

        // Still holding the fast model's lease, the one server could not switch: the retry would fail as busy.
        AssertEx.Equal(2, observed.Count, "the fallback ran");
        rig.AssertCompleted();
        AssertEx.Equal(2, rig.Vllm.Supervisor.Starts.Count);
        AssertEx.Equal(VllmCoordinatorHarness.Entry.Id, rig.Vllm.Coordinator.State.ModelId);
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
    }

    [Test]
    public async Task ASameModelSubAgent_SharesTheTurnsLease()
    {
        await using var rig = await Rig.CreateAsync();
        var leasesDuringChild = -1;
        var runner = rig.Runner(CreateFactory(token => SubAgentTurnAsync(rig, EntryModelId, leases => leasesDuringChild = leases, token)));

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(EntryModelId).Build());

        rig.AssertCompleted();
        AssertEx.Equal(1, rig.Gateway.RecordedRequests.Count, "The child's send reached the turn's server.");
        AssertEx.Equal(1, leasesDuringChild, "The child took no lease of its own.");
        AssertEx.Equal(1, rig.Vllm.Supervisor.Starts.Count);
    }

    [Test]
    public async Task ADifferentModelSubAgent_FailsItsToolCallWithManagedModelBusy_WhileTheParentContinues()
    {
        await using var rig = await Rig.CreateAsync();
        var runner = rig.Runner(CreateFactory(token => SubAgentToolTurnAsync(rig, OtherModelId, token)));

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(EntryModelId).Build());

        // Refused at once: the parent's lease pins the server to its model, and waiting for it to drain would deadlock the parent.
        AssertEx.Equal(typeof(ManagedModelBusyException), rig.ChildFailure?.GetType());
        AssertEx.Equal("parent done", rig.ParentAnswer);
        rig.AssertCompleted();
        AssertEx.Empty(rig.Gateway.RecordedRequests);
        AssertEx.Equal(1, rig.Vllm.Supervisor.Starts.Count);
        AssertEx.Equal(VllmCoordinatorHarness.Entry.Id, rig.Vllm.Coordinator.State.ModelId);
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> ParkedTurnAsync(Rig rig, Observed observed, [EnumeratorCancellation] CancellationToken token)
    {
        yield return new AgentResponseUpdate(ChatRole.Assistant, "first round");
        rig.Vllm.Clock.Advance(VllmServerCoordinator.DefaultIdleTimeout + TimeSpan.FromMinutes(1));
        observed.LeasesWhileParked = rig.Vllm.Coordinator.State.Leases;
        observed.GpuWaitAdmittedWhileParked = await rig.Vllm.Broker.WaitForReleaseAsync(TimeSpan.FromSeconds(1), token);
        yield return new AgentResponseUpdate(ChatRole.Assistant, " second round");
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> CancelledMidStreamAsync(Rig rig,
        CancellationTokenSource cancel,
        Action<int> onMidStream,
        [EnumeratorCancellation] CancellationToken token)
    {
        yield return new AgentResponseUpdate(ChatRole.Assistant, "partial");
        onMidStream(rig.Vllm.Coordinator.State.Leases);
        await cancel.CancelAsync();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        yield return new AgentResponseUpdate(ChatRole.Assistant, "never");
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> SubAgentTurnAsync(Rig rig,
        string childModelId,
        Action<int> onChildSend,
        [EnumeratorCancellation] CancellationToken token)
    {
        // A spawned sub-agent sends through the shared chat client inside the parent's flow, as SubAgentSpawnService does.
        using var child = rig.ChildClient(childModelId);
        var answer = await child.GetResponseAsync([new ChatMessage(ChatRole.User, "child task")], options: null, token);
        onChildSend(rig.Vllm.Coordinator.State.Leases);
        yield return new AgentResponseUpdate(ChatRole.Assistant, answer.Text);
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> SubAgentToolTurnAsync(Rig rig, string childModelId, [EnumeratorCancellation] CancellationToken token)
    {
        var spawn = AIFunctionFactory.Create(async (CancellationToken ct) =>
        {
            using var child = rig.ChildClient(childModelId);
            try
            {
                return (await child.GetResponseAsync([new ChatMessage(ChatRole.User, "child task")], options: null, ct)).Text;
            }
            catch (Exception exception)
            {
                rig.ChildFailure = exception;
                throw;
            }
        }, "spawn_subagent");

        // The parent model asks for the tool, then answers from its (failed) result: MAF's tool loop turns the throw into a tool result.
        using var model = new ScriptedParentChatClient();
        using var parent = model.AsBuilder().UseFunctionInvocation().Build();
        var answer = await parent.GetResponseAsync([new ChatMessage(ChatRole.User, "delegate this")], new ChatOptions
        {
            Tools = [spawn]
        }, token);
        rig.ParentAnswer = answer.Text;
        yield return new AgentResponseUpdate(ChatRole.Assistant, answer.Text);
    }

    private sealed class Observed
    {
        public int LeasesWhileParked { get; set; } = -1;

        public bool GpuWaitAdmittedWhileParked { get; set; } = true;
    }

    /// <summary>A parent model that calls <c>spawn_subagent</c> once, then answers.</summary>
    private sealed class ScriptedParentChatClient : IChatClient
    {
        private int _calls;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var message = Interlocked.Increment(ref _calls) == 1
                ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "spawn_subagent")])
                : new ChatMessage(ChatRole.Assistant, "parent done");
            return Task.FromResult(new ChatResponse(message));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The parent model answers whole responses only.");

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDirectory _socketRoot;

        private Rig(TempDirectory socketRoot, FakeOpenAiGatewayServer gateway, VllmCoordinatorHarness vllm)
        {
            _socketRoot = socketRoot;
            Gateway = gateway;
            Vllm = vllm;
            Endpoint = new VllmManagedExternalEndpoint(vllm.Coordinator);
            Registry = new FakeExternalProviderRegistry().Add(ManagedExternalTestData.Connection(), ManagedExternalTestData.Model(VllmCoordinatorHarness.Entry.Id))
                                                         .Add(ManagedExternalTestData.Connection(), ManagedExternalTestData.Model(VllmCoordinatorHarness.Other.Id));
            Trust = new FakeModelTrustResolver().Register(ManagedExternalTestData.Registration(VllmCoordinatorHarness.Entry.Id))
                                                .Register(ManagedExternalTestData.Registration(VllmCoordinatorHarness.Other.Id));
        }

        public FakeOpenAiGatewayServer Gateway { get; }

        public VllmCoordinatorHarness Vllm { get; }

        public VllmManagedExternalEndpoint Endpoint { get; }

        public FakeExternalProviderRegistry Registry { get; }

        public FakeModelTrustResolver Trust { get; }

        public IWorkerEventDispatcher Dispatcher { get; } = Substitute.For<IWorkerEventDispatcher>();

        public Exception? ChildFailure { get; set; }

        public string? ParentAnswer { get; set; }

        public static async Task<Rig> CreateAsync()
        {
            // Under /tmp itself: sun_path holds 107 bytes.
            var socketRoot = new TempDirectory("xvr", root: "/tmp");
            var socket = Path.Combine(socketRoot.Path, "g.sock");
            var gateway = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
            {
                UnixSocketPath = socket,
                AllowUnlistedModels = true
            });
            var vllm = await VllmCoordinatorHarness.CreateAsync(socketPath: socket);
            return new Rig(socketRoot, gateway, vllm);
        }

        public InvocationRunner Runner(IInvocationAgentFactory factory,
            IProviderStreamResilience? resilience = null,
            Func<IServiceProvider, IReasoningEffortDispatcher>? reasoningEffortDispatcherFactory = null) =>
            CreateRunner(factory,
                eventDispatcher: Dispatcher,
                providerStreamResilience: resilience,
                reasoningEffortDispatcherFactory: reasoningEffortDispatcherFactory,
                externalProviderRegistry: Registry,
                modelTrustResolver: Trust,
                managedEndpoint: Endpoint);

        public ExternalOpenAiChatClient ChildClient(string modelId) =>
            new(Registry, modelId, transportHandlerFactory: null, Endpoint);

        public void AssertCompleted()
        {
            var calls = Dispatcher.ReceivedCalls().Select(static call => call.GetMethodInfo().Name).ToArray();
            AssertEx.Contains(calls, nameof(IWorkerEventDispatcher.ReportInvocationCompletedAsync));
            AssertEx.False(calls.Contains(nameof(IWorkerEventDispatcher.ReportInvocationFailedAsync)), "The turn failed.");
        }

        public async ValueTask DisposeAsync()
        {
            await Vllm.DisposeAsync();
            await Gateway.DisposeAsync();
            _socketRoot.Dispose();
        }
    }
}
