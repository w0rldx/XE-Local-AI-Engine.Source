namespace XE_Local_AI_Engine.Tests.Events;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Events.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

[Category(TestCategories.Unit)]
public sealed class SwarmSlotAdmissionTests
{
    private const string Model = "repo/model:Q4";
    private const long GiB = 1024L * 1024 * 1024;

    [Test]
    public async Task Scheduler_ParkedChatReacquiresAlongsideSharedSwarmSlots()
    {
        using var ledger = new PendingFootprintLedger();
        using var deadline = new CancellationTokenSource(TestBudgets.Contended);
        var scheduler = Scheduler(ledger);
        var chat = Package() with
        {
            ForegroundChat = true,
            ExcludeFromChatStreaming = false
        };
        var changed = scheduler.SlotChanged;
        var id = (await scheduler.AssignForegroundAsync(chat, deadline.Token)).InvocationId;
        AssertEx.True(changed.IsCompletedSuccessfully);
        AssertEx.Equal(id, scheduler.PreferredHolderId);
        AssertEx.True(scheduler.ReleaseSlot(id, forPark: true));
        AssertEx.Null(scheduler.PreferredHolderId);

        using var first = new LlamaServerSwarmScope(Model);
        var a = AssertEx.NotNull(await scheduler.AssignSwarmOrNullAsync(Package(), first, deadline.Token));
        AssertEx.False(scheduler.ReleaseSlot(a.InvocationId, forPark: true));
        var resumed = AssertEx.NotNull(await scheduler.ReacquireSlotAsync(id, deadline.Token));
        AssertEx.Equal(RuntimeModelId.Format(RuntimeIds.LlamaCpp, Model), resumed.ForegroundModel);
        AssertEx.Equal(id, scheduler.PreferredHolderId);
        using var second = new LlamaServerSwarmScope(Model);
        var b = AssertEx.NotNull(await scheduler.AssignSwarmOrNullAsync(Package(), second, deadline.Token));
        AssertEx.Equal(2, first.Slot);
        AssertEx.Equal(3, second.Slot);
        AssertEx.True(scheduler.ReleaseSlot(a.InvocationId));
        AssertEx.True(scheduler.ReleaseSlot(b.InvocationId));
        AssertEx.True(scheduler.ReleaseSlot(id));
    }

    [Test]
    public async Task Scheduler_CancellationAfterPromotionReturnsTheOrdinaryPermit()
    {
        using var ledger = new PendingFootprintLedger();
        using var deadline = new CancellationTokenSource(TestBudgets.Contended);
        var scheduler = Scheduler(ledger);
        using var scope = new LlamaServerSwarmScope(Model);
        var id = (await scheduler.AssignForegroundAsync(Package(), deadline.Token)).InvocationId;
        AssertEx.True(await scheduler.TryPromoteSwarmAsync(id, scope, deadline.Token));
        AssertEx.Equal(new SwarmSlotUsage(1, 2), scheduler.SwarmSlots(Model));

        using var cancel = new CancellationTokenSource();
        var blocked = scheduler.AssignForegroundAsync(Package(), cancel.Token);
        AssertEx.False(blocked.IsCompleted);
        await cancel.CancelAsync();
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => blocked);
        AssertEx.True(scheduler.ReleaseSlot(id));
        AssertEx.False(scheduler.ReleaseSlot(id));
        var next = await scheduler.AssignForegroundAsync(Package(), deadline.Token);
        AssertEx.Equal(next.InvocationId, scheduler.PreferredHolderId);
        AssertEx.True(scheduler.ReleaseSlot(next.InvocationId));
    }

    [Test]
    public async Task WarmPool_PromotesColdHolderAndAdmitsSecondTurnDuringChatThenDrainsForExclusiveWork()
    {
        using var ledger = new PendingFootprintLedger();
        var dispatcher = Create(ledger);
        var first = Package();
        using var firstScope = new LlamaServerSwarmScope(Model);
        await using var a = await dispatcher.ReportInvocationAssignedAsync(first);
        AssertEx.True(await dispatcher.TryPromoteSwarmAsync(first.InvocationId, firstScope, CancellationToken.None));
        AssertEx.Equal(2, firstScope.Slot);

        var chat = Package() with
        {
            ExcludeFromChatStreaming = false
        };
        await using var foreground = await InvocationSlotAdmission.AcquireAsync(dispatcher, chat, CancellationToken.None);
        using var secondScope = new LlamaServerSwarmScope(Model);
        await using var b = await dispatcher.AssignSwarmAsync(Package(), secondScope, CancellationToken.None);
        AssertEx.Equal(3, secondScope.Slot);
        AssertEx.Equal(new SwarmSlotUsage(2, 2), dispatcher.SwarmSlots(Model));
        AssertEx.Equal(3, dispatcher.GetLiveSnapshot().Live.Count);
        AssertEx.Equal(chat.InvocationId, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);

        await foreground.DisposeAsync();
        AssertEx.Equal(first.InvocationId, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);
        using var cancelled = new CancellationTokenSource();
        var other = InvocationSlotAdmission.AcquireAsync(dispatcher, chat with
        {
            ModelProfile = "other"
        }, cancelled.Token);
        AssertEx.False(other.IsCompleted);
        await cancelled.CancelAsync();
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => other);

        var exclusive = dispatcher.ReportInvocationAssignedAsync(Package());
        AssertEx.False(exclusive.IsCompleted);
        await a.DisposeAsync();
        await a.DisposeAsync();
        AssertEx.Equal(new SwarmSlotUsage(1, 2), dispatcher.SwarmSlots(Model));
        AssertEx.False(exclusive.IsCompleted);
        await b.DisposeAsync();
        await using var last = await exclusive.WaitAsync(TimeSpan.FromSeconds(5));
        AssertEx.Equal(new SwarmSlotUsage(0, 2), dispatcher.SwarmSlots(Model));
        AssertEx.Equal(1, dispatcher.GetLiveInvocations().Count);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PressureOrGenerationLoss_LeavesOrdinaryHolderInPlace(bool replaced)
    {
        using var ledger = new PendingFootprintLedger();
        using var pending = ledger.Reserve(new ResourceFootprint(replaced ? 0 : 7 * GiB, 0));
        var dispatcher = Create(ledger, replaced);
        var first = Package();
        using var scope = new LlamaServerSwarmScope(Model);
        await using var a = await dispatcher.AssignSwarmAsync(first, scope, CancellationToken.None);
        AssertEx.False(await dispatcher.TryPromoteSwarmAsync(first.InvocationId, scope, CancellationToken.None));
        AssertEx.Equal(0, scope.Slot);
        var chat = InvocationSlotAdmission.AcquireAsync(dispatcher, Package(), CancellationToken.None);
        AssertEx.False(chat.IsCompleted);
        await a.DisposeAsync();
        await using var admitted = await chat.WaitAsync(TimeSpan.FromSeconds(5));
        AssertEx.Equal(1, dispatcher.GetLiveInvocations().Count);
    }

    [Test]
    public async Task ParkedForegroundChat_RejoinsItsPoolAndStillAllowsAnotherSwarmTurn()
    {
        using var ledger = new PendingFootprintLedger();
        var dispatcher = Create(ledger);
        var chat = Package() with
        {
            ExcludeFromChatStreaming = false
        };
        await using var foreground = await InvocationSlotAdmission.AcquireAsync(dispatcher, chat, CancellationToken.None);
        AssertEx.True(dispatcher.ReleaseSlotForPark(chat.InvocationId));
        using var first = new LlamaServerSwarmScope(Model);
        await using var a = await dispatcher.AssignSwarmAsync(Package(), first, CancellationToken.None);

        using var deadline = new CancellationTokenSource(TestBudgets.Contended);
        await dispatcher.ReacquireSlotAsync(chat.InvocationId, deadline.Token);
        AssertEx.Equal(chat.InvocationId, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);
        using var second = new LlamaServerSwarmScope(Model);
        await using var b = await dispatcher.AssignSwarmAsync(Package(), second, deadline.Token);

        AssertEx.Equal(new SwarmSlotUsage(2, 2), dispatcher.SwarmSlots(Model));
    }

    [Test]
    public async Task Admission_RequiresFreshMemoryForTheServingDevice()
    {
        using var ledger = new PendingFootprintLedger();
        var memory = Substitute.For<ILiveMemorySampler>();
        memory.SampleFreshAsync(Arg.Any<CancellationToken>()).Returns(Sample(index: 1), Sample(index: 0));
        var dispatcher = Create(ledger, sampler: memory);
        var turn = Package();
        using var demand = new LlamaServerSwarmScope(Model);
        await using var lease = await dispatcher.ReportInvocationAssignedAsync(turn);

        AssertEx.False(await dispatcher.TryPromoteSwarmAsync(turn.InvocationId, demand, CancellationToken.None));
        AssertEx.True(await dispatcher.TryPromoteSwarmAsync(turn.InvocationId, demand, CancellationToken.None));
        await memory.Received(2).SampleFreshAsync(Arg.Any<CancellationToken>());
        await memory.DidNotReceive().SampleAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task FailedNotification_ReleasesExactlyItsOwnPermit()
    {
        using var ledger = new PendingFootprintLedger();
        var dispatcher = Create(ledger);
        dispatcher.InvocationStateChanged += Fail;
        using (var scope = new LlamaServerSwarmScope(Model))
        {
            await AssertEx.ThrowsAsync<InvalidOperationException>(() => dispatcher.AssignSwarmAsync(Package(), scope, CancellationToken.None));
        }

        await AssertEx.ThrowsAsync<InvalidOperationException>(() => dispatcher.ReportInvocationAssignedAsync(Package()));
        dispatcher.InvocationStateChanged -= Fail;
        AssertEx.Null(dispatcher.SlotHolder);
        AssertEx.Empty(dispatcher.GetLiveInvocations());
        AssertEx.Equal(new SwarmSlotUsage(0, 2), dispatcher.SwarmSlots(Model));
        await using var lease = await dispatcher.ReportInvocationAssignedAsync(Package()).WaitAsync(TimeSpan.FromSeconds(5));

        static void Fail(object? sender, InvocationStateChangedEventArgs state) =>
            throw new InvalidOperationException("Observer failed.");
    }

    private static RuntimePackage Package() =>
        RuntimePackageBuilder.Valid().WithInvocationId(Guid.NewGuid()).WithConversationId(Guid.NewGuid()).Build() with
        {
            ModelProfile = RuntimeModelId.Format(RuntimeIds.LlamaCpp, Model),
            ExcludeFromChatStreaming = true,
            RequireNodeManagedLlama = true
        };

    private static LiveMemorySample Sample(int index) =>
        new()
        {
            TotalRamBytes = 32 * GiB,
            AvailableRamBytes = 16 * GiB,
            Gpus =
            [
                new GpuMemorySample
                {
                    Index = index,
                    TotalVramBytes = 16 * GiB,
                    AvailableVramBytes = 7 * GiB,
                    UsedVramBytes = 9 * GiB
                }
            ]
        };

    private static InvocationSlotScheduler Scheduler(PendingFootprintLedger ledger)
    {
        var live = new Dictionary<Guid, InvocationState>();
        return new InvocationSlotScheduler(Admission(ledger), Assign, live, new Dictionary<Guid, InvocationState>());

        InvocationState Assign(RuntimePackage package)
        {
            var state = new InvocationState
            {
                InvocationId = package.InvocationId,
                ModelUsed = package.ModelProfile,
                ExcludeFromChatStreaming = package.ExcludeFromChatStreaming,
                ForegroundModel = package.ForegroundChat ? package.ModelProfile : null
            };
            live.Add(state.InvocationId, state);
            return state.Clone();
        }
    }

    private static WorkerEventDispatcher Create(PendingFootprintLedger ledger, bool replace = false, ILiveMemorySampler? sampler = null) =>
        new(Substitute.For<IInvocationRunner>(), Substitute.For<IInvocationHistory>(),
            NullLogger<WorkerEventDispatcher>.Instance, TimeProvider.System, Admission(ledger, replace, sampler));

    private static SwarmSlotAdmission Admission(PendingFootprintLedger ledger, bool replace = false, ILiveMemorySampler? sampler = null)
    {
        if (sampler is null)
        {
            sampler = Substitute.For<ILiveMemorySampler>();
            sampler.SampleFreshAsync(Arg.Any<CancellationToken>()).Returns(Sample(index: 0));
        }

        var endpoint = new LlamaServerEndpoint
        {
            ModelName = Model,
            Role = ModelRole.Chat,
            BaseAddress = new Uri("http://127.0.0.1:8080/v1"),
            ParallelSlots = 4,
            VerifiedSwarmPool = true
        };
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.FindRunningEndpoint(Model, ModelRole.Chat).Returns(endpoint);
        supervisor.IsGrantedProcessServing(endpoint).Returns(true);
        supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat).Returns(_ =>
            LlamaServerLeaseAcquisition.Granted(new RecordingInferenceLease(), replace
                ? endpoint with
                {
                }
                : endpoint));
        return new SwarmSlotAdmission(supervisor, sampler, ledger, new LlamaServerLaunchPolicyOptions(), NullLogger<SwarmSlotAdmission>.Instance);
    }
}
