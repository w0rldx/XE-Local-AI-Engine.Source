namespace XE_Local_AI_Engine.Tests.Vllm;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Capacity;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The managed vLLM server as a GPU device tenant (ADR 0005 amendment 2026-11-28), through the REAL GPU work gate, idle-holder
///     broker and llama runtime-mutation gate (inside the real llama supervisor); only the vLLM process is a fake.
/// </summary>
/// <remarks>Bare demand never reaches a tenant, explicit waits do, and a tenant never latches.</remarks>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmGpuTenantTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    /// <summary>The first embedding of a knowledge-base turn must not stop the server that turn talks to.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LlamaEnsures_LeaseAcquisitions_AndGateRefusals_NeverStopTheServer_ThePidIsUnchanged(bool busy)
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        var lease = await vllm.AcquireReadyAsync();
        if (!busy)
        {
            await lease.DisposeAsync();
        }

        var pid = FakeVllmServerSupervisor.ProcessIdOf(vllm.Coordinator.CurrentGeneration!.Value);

        _ = await gpu.Supervisor.EnsureRunningAsync("embedder", ModelRole.Embedding, CancellationToken.None).WaitAsync(TestBudgets.Contended);
        using (await gpu.Supervisor.EnterRuntimeMutationSharedAsync(CancellationToken.None))
        {
            // An ordinary ensure's shared entry: bare demand, raised once.
        }

        var mutation = await gpu.Supervisor.AcquireRuntimeMutationLeaseOrNullAsync(CancellationToken.None);
        if (mutation is not null)
        {
            await mutation.DisposeAsync();
        }

        AssertEx.False(gpu.Gate.TryBeginExclusive(GpuWorkKind.TrainingRun, out _), "The server's shared hold refuses exclusive work.");

        AssertEx.Empty(vllm.Supervisor.Stops, "Bare demand reached the tenant.");
        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase);
        AssertEx.Equal(pid, FakeVllmServerSupervisor.ProcessIdOf(vllm.Coordinator.CurrentGeneration.Value), "The vLLM process changed.");
        await lease.DisposeAsync();
        await gpu.Supervisor.EvictAllRolesAsync("embedder", CancellationToken.None);
    }

    [Test]
    public async Task AnExplicitWait_StopsAnIdleServer_AndTheOneRetryAdmitsTheExport()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        await (await vllm.AcquireReadyAsync()).DisposeAsync();

        using var export = await gpu.Gate.BeginExclusiveOrNullAsync(gpu.Broker, GpuWorkKind.Export, CancellationToken.None).WaitAsync(TestBudgets.Contended);

        AssertEx.NotNull(export, "The idle server yielded and the retry admitted.");
        AssertEx.Equal(GpuWorkKind.Export, gpu.Gate.ExclusiveKind!.Value);
        AssertEx.Equal("1", string.Join(',', vllm.Supervisor.Stops));
        AssertEx.Equal(VllmServerPhase.Stopped, vllm.Coordinator.State.Phase);
        AssertEx.False(vllm.UseLockHeld());
    }

    [Test]
    public async Task AnExplicitWait_AgainstABusyServer_RefusesAtOnce()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        await using var lease = await vllm.AcquireReadyAsync();

        var waiting = gpu.Broker.WaitForReleaseAsync(Bound, CancellationToken.None);

        AssertEx.True(waiting.IsCompleted, "A busy tenant answers at once; the bound is never waited out.");
        AssertEx.False(await waiting);
        AssertEx.Null(await gpu.Gate.BeginExclusiveOrNullAsync(gpu.Broker, GpuWorkKind.Export, CancellationToken.None));
        AssertEx.Empty(vllm.Supervisor.Stops);
    }

    /// <summary>The start's one retry stops an idle Model Lab worker; the tenant registers only after it, so the wait never includes the server itself.</summary>
    [Test]
    public async Task TheServersOwnStart_BesideAnIdleModelLabWorker_EvictsIt_AndNeverWaitsOnItself()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        var holder = await gpu.AdmitIdleAsync();

        await using var lease = await vllm.AcquireReadyAsync();

        AssertEx.Equal(1, holder.EvictionCount, "The idle worker was evicted once.");
        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase, "Had the start waited on itself, its own Starting answer would have refused it.");
        AssertEx.True(gpu.Gate.Holders.Contains(GpuWorkKind.VllmServer));
    }

    /// <summary>Before the shared hold no tenant exists: exclusive work admits, and the start is then refused naming it.</summary>
    [Test]
    public async Task DemandBeforeRegistration_AdmitsTheExclusiveWork_AndTheStartRefusesNamingIt()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeMayAnswer = new TaskCompletionSource<VllmRuntimePrerequisiteReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        vllm.Runtime.Probe.ProbeAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            probing.TrySetResult();
            return probeMayAnswer.Task;
        });
        var acquiring = vllm.Coordinator.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);
        await probing.Task.WaitAsync(TestBudgets.Contended);

        using var export = await gpu.Gate.BeginExclusiveOrNullAsync(gpu.Broker, GpuWorkKind.Export, CancellationToken.None);
        AssertEx.NotNull(export, "Nothing held the GPU yet, so the export admits.");
        probeMayAnswer.SetResult(VllmRuntimeHarness.SupportedReport());

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => acquiring);
        AssertEx.Contains(refused.Message, "a model export");
        AssertEx.Empty(vllm.Supervisor.Starts);
        AssertEx.False(vllm.UseLockHeld());
        AssertEx.Equal(GpuWorkKind.Export, gpu.Gate.ExclusiveKind!.Value);
    }

    /// <summary>During the spawn the tenant answers no at once, and nothing is latched: the server stays up after its turn.</summary>
    [Test]
    public async Task DemandDuringTheSpawn_IsRefusedAtOnce_AndNeverLatched()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        vllm.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquiring = vllm.Coordinator.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => vllm.Supervisor.Starts.Count == 1, TestBudgets.Contended);

        AssertEx.False(await gpu.Broker.WaitForReleaseAsync(Bound, CancellationToken.None), "A starting tenant answers no at once.");
        AssertEx.Null(await gpu.Gate.BeginExclusiveOrNullAsync(gpu.Broker, GpuWorkKind.Export, CancellationToken.None));

        vllm.Supervisor.StartGate.SetResult();
        await (await acquiring.WaitAsync(TestBudgets.Contended)).DisposeAsync();

        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase, "A demand that gave up left no pending stop.");
        AssertEx.Empty(vllm.Supervisor.Stops);
    }

    /// <summary>The turn that asked for the server holds it from the start, so a demand at the moment of ready finds it busy.</summary>
    [Test]
    public async Task DemandAtReady_FindsTheServerHeldForTheWaitingTurn()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        Task<bool>? atReady = null;
        vllm.Supervisor.AtReady = () => atReady = gpu.Broker.WaitForReleaseAsync(Bound, CancellationToken.None);

        await using var lease = await vllm.AcquireReadyAsync();

        AssertEx.False(await AssertEx.NotNull(atReady));
        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase);
        AssertEx.Equal(1, vllm.Coordinator.State.Leases);
        AssertEx.Empty(vllm.Supervisor.Stops);
    }

    /// <summary>Claims racing the last release are serialized by the one lock: the server is never stopped or started twice.</summary>
    [Test]
    public async Task ClaimsRacingTheLastRelease_AreSerialized_AndNeverLoseTheServer()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        var first = await vllm.AcquireReadyAsync();

        var claims = Enumerable.Range(0, 32)
                               .Select(index => Task.Run(async () =>
                               {
                                   if (index == 0)
                                   {
                                       await first.DisposeAsync();
                                       return;
                                   }

                                   await (await vllm.Coordinator.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None)).DisposeAsync();
                               }))
                               .ToArray();
        await Task.WhenAll(claims).WaitAsync(TestBudgets.Contended);

        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase);
        AssertEx.Equal(0, vllm.Coordinator.State.Leases);
        AssertEx.Equal("1", string.Join(',', vllm.Supervisor.Starts), "The server was started once.");
        AssertEx.Empty(vllm.Supervisor.Stops);
        AssertEx.Equal(1, vllm.Clock.ArmedTimerCount, "Exactly one idle timer is armed after the last release.");
    }

    /// <summary>A demand refused while busy is not remembered: the server is not stopped at its next idle point.</summary>
    [Test]
    public async Task ABusyTimeDemand_DoesNotStopTheServerAtTheNextIdlePoint()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        var lease = await vllm.AcquireReadyAsync();

        AssertEx.False(await gpu.Broker.WaitForReleaseAsync(Bound, CancellationToken.None));
        AssertEx.False(gpu.Gate.TryBeginExclusive(GpuWorkKind.EvaluationRun, out _));
        await lease.DisposeAsync();
        await AssertEx.SettleAsync();

        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase);
        AssertEx.Empty(vllm.Supervisor.Stops);
        AssertEx.Equal(1, vllm.Clock.ArmedTimerCount, "Only the idle timer is armed.");
    }

    /// <summary>A Model Lab admission's own lease raises no demand, and a tenant is not a lease holder: the idle-preemptible reading is unchanged.</summary>
    [Test]
    public async Task ATenant_IsNoLeaseHolder_ForTheIdlePreemptibleReading()
    {
        await using var gpu = new IdleHolderHarness();
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gpu.Gate, gpu.Broker);
        await (await vllm.AcquireReadyAsync()).DisposeAsync();

        AssertEx.False(gpu.Broker.IsIdlePreemptible, "An idle tenant never makes the exclusive-holder reading say idle.");
        AssertEx.Null(gpu.Gate.ExclusiveKind, "The server holds the gate shared, never exclusively.");
    }
}
