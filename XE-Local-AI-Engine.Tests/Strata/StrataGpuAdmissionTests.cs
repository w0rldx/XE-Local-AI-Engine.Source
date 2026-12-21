namespace XE_Local_AI_Engine.Tests.Strata;

using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TUnit.Core.Enums;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp.Implementation;
using XE_Local_AI_Engine.Providers.Strata.Contracts;
using XE_Local_AI_Engine.Providers.WhisperCpp.Implementation;
using XE_Local_AI_Engine.Tests.Capacity;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;

[Category(TestCategories.Unit)]
public sealed class StrataGpuAdmissionTests
{
    private readonly WhisperRuntimeActivityGate _speech = new();
    private readonly ImageRuntimeActivityGate _images = new();
    private readonly IGpuIdleHolder _holder = Substitute.For<IGpuIdleHolder>();
    private readonly IGpuModelLoadAdmission _loads = Substitute.For<IGpuModelLoadAdmission>();

    private StrataGpuAdmission Admission(IdleHolderHarness gpu, IServiceScopeFactory? scopes = null) =>
        new(gpu.Gate, gpu.Broker, gpu.Supervisor, _speech, _images, _loads, scopes ?? Substitute.For<IServiceScopeFactory>());

    [Test]
    public async Task RefusesActiveLlama_ThenEvictsIdleAndBlocksEverySpawnPathUntilReleased()
    {
        await using var gpu = new IdleHolderHarness();
        var admission = Admission(gpu);
        _ = await gpu.Supervisor.EnsureRunningAsync("resident", ModelRole.Chat, CancellationToken.None);
        using (AssertEx.NotNull(gpu.Supervisor.TryAcquireInferenceLease("resident", ModelRole.Chat).Lease))
        {
            _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() => admission.ReserveAsync(_holder, CancellationToken.None));
            AssertEx.Empty(gpu.Gate.Holders);
        }

        await using (await admission.ReserveAsync(_holder, CancellationToken.None))
        {
            AssertEx.Empty(gpu.Supervisor.ListRunningProcesses());
            AssertEx.True(gpu.Supervisor.IsKeepWarmSuppressed());
            AssertEx.Equal(GpuWorkKind.StrataServer, gpu.Gate.ExclusiveKind!.Value);
            AssertEx.True(_speech.GetSnapshot().MutationReserved);
            AssertEx.True(_images.GetSnapshot().MutationReserved);
            _holder.DidNotReceive().RequestPreemption();
            AssertEx.False(gpu.Gate.TryBeginShared(GpuWorkKind.VllmServer, out _));
            _holder.Received(1).RequestPreemption();
        }

        AssertEx.False(gpu.Supervisor.IsKeepWarmSuppressed());
        AssertEx.False(_speech.GetSnapshot().IsBusy);
        AssertEx.False(_images.GetSnapshot().IsBusy);
        AssertEx.Empty(gpu.Gate.Holders);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OtherResidents_RefuseAndReturnPartialReservations(bool image)
    {
        await using var gpu = new IdleHolderHarness();
        IRuntimeActivityGate gate = image ? _images : _speech;
        AssertEx.Succeeded(gate.TryAcquireResidentProcessLease(out var lease));
        using var resident = lease;
        _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() => Admission(gpu).ReserveAsync(_holder, CancellationToken.None));
        AssertEx.Empty(gpu.Gate.Holders);
        AssertEx.False(_speech.GetSnapshot().MutationReserved);
        AssertEx.False(_images.GetSnapshot().MutationReserved);
        gpu.Broker.RequestPreemption();
        _holder.DidNotReceive().RequestPreemption();
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task RefusesBusyVllm_ThenHandsOverAfterVerifiedIdleStop()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        await using (await vllm.AcquireReadyAsync())
        {
            _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() => Admission(gpu).ReserveAsync(_holder, CancellationToken.None));
            AssertEx.Empty(vllm.Supervisor.Stops);
        }

        AssertEx.Succeeded(_speech.TryAcquireJobLease(out var speech));
        using (speech)
        {
            _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() => Admission(gpu).ReserveAsync(_holder, CancellationToken.None));
            AssertEx.Empty(vllm.Supervisor.Stops);
        }

        await using var hold = await Admission(gpu).ReserveAsync(_holder, CancellationToken.None);
        AssertEx.Equal(1, vllm.Supervisor.Stops.Count);
        AssertEx.Equal(GpuWorkKind.StrataServer, gpu.Gate.ExclusiveKind!.Value);
    }

    [Test]
    public async Task FaultWhileClosingLlama_StillReleasesBothActivityGatesAndTheExclusiveHolder()
    {
        await using var gpu = new IdleHolderHarness();
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        var lease = Substitute.For<ILlamaServerRuntimeMutationLease>();
        supervisor.ListRunningProcesses().Returns([]);
        supervisor.AcquireRuntimeMutationLeaseOrNullAsync(Arg.Any<CancellationToken>(), raisesDemand: false).Returns(lease);
        lease.When(static holder => holder.DisposeAsync().AsTask()).Do(static _ => throw new IOException("test"));
        var admission = new StrataGpuAdmission(gpu.Gate, gpu.Broker, supervisor, _speech, _images, _loads, Substitute.For<IServiceScopeFactory>());
        var hold = await admission.ReserveAsync(_holder, CancellationToken.None);
        _ = await AssertEx.ThrowsAsync<IOException>(() => hold.DisposeAsync().AsTask());
        AssertEx.False(_speech.GetSnapshot().IsBusy);
        AssertEx.False(_images.GetSnapshot().IsBusy);
        AssertEx.Empty(gpu.Gate.Holders);
        gpu.Broker.RequestPreemption();
        _holder.DidNotReceive().RequestPreemption();
    }

    [Test]
    public async Task RefusesLowMemory_AndReturnsTheStartupTicket()
    {
        await using var gpu = new IdleHolderHarness();
        var capacity = Substitute.For<ICapacityService>();
        var footprint = new ResourceFootprint(StrataRecipe.Qwen4.RequiredVramBytes, StrataGpuAdmission.RequiredRam);
        capacity.TryReserveFixedFootprintAsync(footprint, Arg.Any<CancellationToken>()).Returns(FixedFootprintReservation.Refused("low RAM"));
        await using var services = new ServiceCollection().AddSingleton(capacity).BuildServiceProvider();
        var ticket = Substitute.For<IDisposable>();
        _loads.AcquireAsync(Arg.Any<CancellationToken>()).Returns(ticket);
        var session = Substitute.For<IStrataSession>();
        var admission = Admission(gpu, services.GetRequiredService<IServiceScopeFactory>());
        var refusal = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() =>
            admission.StartAsync(session, StrataRecipe.Qwen4, 16384, CancellationToken.None));
        AssertEx.Equal("low RAM", refusal.Message);
        ticket.Received(1).Dispose();
        await session.DidNotReceiveWithAnyArgs().StartAsync(default, default);
    }
}
