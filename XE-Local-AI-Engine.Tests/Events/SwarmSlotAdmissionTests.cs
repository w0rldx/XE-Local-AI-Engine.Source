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
    public async Task WarmPool_PromotesColdHolderAndAdmitsSecondTurnDuringChatThenDrainsForExclusiveWork()
    {
        using var ledger = new PendingFootprintLedger();
        var dispatcher = Create(ledger);
        var first = Package();
        using var firstScope = new LlamaServerSwarmScope(Model);
        await using var a = await dispatcher.ReportInvocationAssignedAsync(first);
        AssertEx.True(await dispatcher.TryPromoteSwarmAsync(first.InvocationId, firstScope, CancellationToken.None));
        AssertEx.Equal(2, firstScope.Slot);

        var chat = Package() with { ExcludeFromChatStreaming = false };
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
        var other = InvocationSlotAdmission.AcquireAsync(dispatcher, chat with { ModelProfile = "other" }, cancelled.Token);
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

        static void Fail(object? sender, InvocationStateChangedEventArgs state) => throw new InvalidOperationException("Observer failed.");
    }

    private static RuntimePackage Package() =>
        RuntimePackageBuilder.Valid().WithInvocationId(Guid.NewGuid()).WithConversationId(Guid.NewGuid()).Build() with
        {
            ModelProfile = RuntimeModelId.Format(RuntimeIds.LlamaCpp, Model), ExcludeFromChatStreaming = true, RequireNodeManagedLlama = true
        };

    private static WorkerEventDispatcher Create(PendingFootprintLedger ledger, bool replace = false)
    {
        var hardware = Substitute.For<IHardwareProfiler>();
        hardware.GetProfileAsync(true, Arg.Any<CancellationToken>()).Returns(new HardwareProfile
        {
            GpuVendor = GpuVendor.Nvidia, GpuAccelAvailable = true, VramKnown = true, VramBytes = 16 * GiB, AvailableVramBytes = 7 * GiB,
            TotalRamBytes = 32 * GiB, AvailableRamBytes = 16 * GiB, CpuCores = 8, FreeDiskBytes = 10 * GiB
        });
        var endpoint = new LlamaServerEndpoint
        {
            ModelName = Model, Role = ModelRole.Chat, BaseAddress = new Uri("http://127.0.0.1:8080/v1"), ParallelSlots = 4, VerifiedSwarmPool = true
        };
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.FindRunningEndpoint(Model, ModelRole.Chat).Returns(endpoint);
        supervisor.IsGrantedProcessServing(endpoint).Returns(true);
        supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat).Returns(_ =>
            LlamaServerLeaseAcquisition.Granted(new RecordingInferenceLease(), replace ? endpoint with { } : endpoint));
        var admission = new SwarmSlotAdmission(supervisor, hardware, ledger, new LlamaServerLaunchPolicyOptions(), NullLogger<SwarmSlotAdmission>.Instance);
        return new WorkerEventDispatcher(Substitute.For<IInvocationRunner>(), Substitute.For<IInvocationHistory>(),
            NullLogger<WorkerEventDispatcher>.Instance, TimeProvider.System, admission);
    }
}
