namespace XE_Local_AI_Engine.Tests.Vllm;

using Microsoft.Extensions.Logging;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The coordinator's start sequence, leases, stops and generations over the real gate, broker, ledger, capacity service,
///     runtime use lock and model store; only the process (a fake supervisor) and the load ticket's holder are the test's.
/// </summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmServerCoordinatorTests
{
    private static readonly string EntryId = VllmCoordinatorHarness.Entry.Id;

    [Test]
    public async Task TheReservation_IsTakenOnlyAfterTheTicket_CountedOnce_AndReleasedAtReady()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        using var ticket = await harness.LoadAdmission.AcquireAsync(CancellationToken.None);
        harness.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var acquiring = harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.LoadAdmission.Waiting == 1, TestBudgets.Contended, "The start never queued for the ticket.");

        AssertEx.Equal(default, harness.Ledger.Reserved, "Nothing is booked before the ticket.");
        AssertEx.Empty(harness.Supervisor.Starts);
        AssertEx.True(harness.Gate.Holders.Contains(GpuWorkKind.VllmServer), "The shared hold is taken before the ticket.");
        AssertEx.True(harness.UseLockHeld(), "The runtime use lock is held from the first step.");
        AssertEx.Equal(VllmServerPhase.Starting, harness.Coordinator.State.Phase);

        ticket.Dispose();
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The spawn never began.");
        AssertEx.Equal(VllmCoordinatorHarness.ExpectedFootprint, harness.Ledger.Reserved, "The rounded allocation plus the context, booked exactly once.");
        AssertEx.True(harness.LoadAdmission.IsHeld, "The ticket is held through the load.");

        harness.Supervisor.StartGate.SetResult();
        await using var lease = await acquiring.WaitAsync(TestBudgets.Contended);

        AssertEx.Equal(default, harness.Ledger.Reserved, "Ready releases the reservation: live free VRAM nets the server out.");
        AssertEx.False(harness.LoadAdmission.IsHeld, "Ready releases the ticket.");
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);
        AssertEx.Equal(1L, lease.Generation);
        AssertEx.Equal(VllmRuntimeHarness.GpuUuid, harness.Supervisor.LastRequest!.GpuUuid, "The start is pinned to the probed GPU.");
        AssertEx.True(harness.Gate.Holders.Contains(GpuWorkKind.VllmServer), "The shared hold lasts until a verified stop.");
    }

    /// <summary>A load that finished while the start queued (a whisper model) is in the live free figure the fit check reads after the ticket.</summary>
    [Test]
    public async Task AnInterveningLoad_DuringTheTicketWait_IsSeenByTheFitCheck()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        using var ticket = await harness.LoadAdmission.AcquireAsync(CancellationToken.None);
        var acquiring = harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.LoadAdmission.Waiting == 1, TestBudgets.Contended);

        harness.Profile = harness.Profile with
        {
            AvailableVramBytes = 3 * VllmCoordinatorHarness.Gib
        };
        ticket.Dispose();

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => acquiring);
        AssertEx.Contains(refused.Message, "is needed");
        AssertEx.Contains(refused.Message, "3.0 GiB is free");
        AssertEx.Empty(harness.Supervisor.Starts, "Nothing is spawned into memory that is not free.");
        await AssertReleasedAsync(harness);
        AssertEx.Equal(refused.Message, harness.Coordinator.State.LastFailure);
    }

    [Test]
    [Arguments("indeterminate")]
    [Arguments("unknown free")]
    [Arguments("not NVIDIA")]
    public async Task AnUnreliableGpuReading_RefusesTheStart(string reading)
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        harness.Profile = reading switch
        {
            "indeterminate" => harness.Profile with
            {
                GpuProbeIndeterminate = true
            },
            "unknown free" => harness.Profile with
            {
                AvailableVramBytes = null
            },
            _ => harness.Profile with
            {
                GpuVendor = GpuVendor.Amd
            }
        };

        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        AssertEx.Empty(harness.Supervisor.Starts);
        await AssertReleasedAsync(harness);
    }

    /// <summary>llama's CPU fallback erases the GPU from the effective profile; the fit check reads the raw, force-refreshed one.</summary>
    [Test]
    public async Task ALlamaCpuFallback_DoesNotEraseTheGpu()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();

        await using var lease = await harness.AcquireReadyAsync();

        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);
        _ = await harness.Profiler.Received().GetProfileAsync(forceRefresh: true, Arg.Any<CancellationToken>());
        _ = await harness.Audit.DidNotReceiveWithAnyArgs().GetEffectiveProfileAsync(default, default);
    }

    [Test]
    public async Task CancellationWhileQueued_ReleasesEverything()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        using var ticket = await harness.LoadAdmission.AcquireAsync(CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var acquiring = harness.Coordinator.AcquireAsync(EntryId, cancel.Token);
        await AssertEx.EventuallyAsync(() => harness.LoadAdmission.Waiting == 1, TestBudgets.Contended);

        await cancel.CancelAsync();

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => acquiring);
        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Phase == VllmServerPhase.Stopped && harness.LoadAdmission.Waiting == 0,
            TestBudgets.Contended, "The detached start did not give up once nobody waited for it.");
        AssertEx.Empty(harness.Supervisor.Starts);
        ticket.Dispose();
        await AssertReleasedAsync(harness);
    }

    /// <summary>
    ///     A caller arriving after the last waiter left a start, but before that start's cancellation lands, waits the cancelled
    ///     start out and starts its own instead of joining the one being cancelled.
    /// </summary>
    [Test]
    public async Task ACallerJoiningBetweenTheLastDepartureAndTheCancel_StartsItsOwnServer()
    {
        VllmCoordinatorHarness? rig = null;
        Task<VllmServerLease>? joined = null;
        await using var harness = await VllmCoordinatorHarness.CreateAsync(beforeAbandonedStartCancel: () => joined ??= rig!.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        rig = harness;
        harness.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var departing = new CancellationTokenSource();
        var first = harness.Coordinator.AcquireAsync(EntryId, departing.Token);
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The first start never spawned.");

        await departing.CancelAsync();
        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => first);
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 2, TestBudgets.Contended, "The joining caller did not start its own server.");
        harness.Supervisor.StartGate.SetResult();

        await using var lease = await AssertEx.NotNull(joined).WaitAsync(TestBudgets.Contended);
        AssertEx.Equal(2L, lease.Generation);
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);
        AssertEx.Equal(1, harness.Coordinator.State.Leases);
    }

    /// <summary>A failure gives back everything it took; one whose kill was not verified keeps the hold the GPU still needs.</summary>
    [Test]
    public async Task AFailedStart_ReleasesInReverse_AndAnUnverifiedOneKeepsTheHolds()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        harness.Supervisor.StartFailure = new VllmServerStartException("The vLLM server ran out of GPU memory while starting.")
        {
            Failure = VllmServerStartFailure.InsufficientGpuMemory,
            StderrTail = "CUDA out of memory"
        };

        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        await AssertReleasedAsync(harness);
        AssertEx.Equal("CUDA out of memory", harness.Coordinator.State.LastFailureTail);

        harness.Supervisor.StartFailure = new VllmServerStartException("The vLLM server did not stop.")
        {
            Verified = false
        };
        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        AssertEx.Equal(VllmServerPhase.StopUnverified, harness.Coordinator.State.Phase);
        AssertEx.True(harness.Gate.Holders.Contains(GpuWorkKind.VllmServer), "An unconfirmed process keeps the GPU hold.");
        AssertEx.True(harness.UseLockHeld(), "And the runtime use lock, so no install pulls the env from under it.");
        AssertEx.Equal(default, harness.Ledger.Reserved, "The booking is released: a surviving worker shows in live free VRAM.");
        AssertEx.False(harness.LoadAdmission.IsHeld);
    }

    /// <summary>A start while the models volume is unmounted is refused as offline, starts nothing and creates no models root.</summary>
    [Test]
    public async Task AStartWhileTheModelsRootIsMissing_IsRefusedAsOffline_AndCreatesNoRoot()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var root = harness.Store.Root;
        Directory.Move(root, root + ".away");
        VllmServerStartException refused;
        try
        {
            refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
            AssertEx.False(Directory.Exists(root), "The start created the models root.");
        }
        finally
        {
            Directory.Move(root + ".away", root);
        }

        AssertEx.Equal(VllmServerStartFailure.Busy, refused.Failure, "No request ran: a verify keeps its pass.");
        AssertEx.Contains(refused.Message, "offline");
        AssertEx.Empty(harness.Supervisor.Starts);
        await AssertReleasedAsync(harness);
    }

    /// <summary>A nested sub-agent on another managed model fails at once instead of waiting on its parent's server.</summary>
    [Test]
    public async Task ADifferentModel_WhileLeased_IsRefusedAtOnce_AndSwitchesOnceIdle()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();

        var other = harness.Coordinator.AcquireAsync(VllmCoordinatorHarness.Other.Id, CancellationToken.None);

        AssertEx.True(other.IsCompleted, "The refusal is immediate, not a drain wait.");
        _ = await AssertEx.ThrowsAsync<ManagedModelBusyException>(() => other);
        AssertEx.Empty(harness.Supervisor.Stops);

        await lease.DisposeAsync();
        await using var switched = await harness.AcquireReadyAsync(VllmCoordinatorHarness.Other.Id);

        AssertEx.Equal(VllmCoordinatorHarness.Other.Id, harness.Coordinator.State.ModelId);
        AssertEx.Equal(2L, switched.Generation);
        AssertEx.Equal("1", string.Join(',', harness.Supervisor.Stops), "The idle server on the first model was stopped first.");
        AssertEx.Equal("1,2", string.Join(',', harness.Supervisor.Starts));
    }

    [Test]
    public async Task AStopThatIsNotVerified_KeepsTheGate_AndRefusesStarts_UntilAStopVerifies()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync()).DisposeAsync();
        harness.Supervisor.StopVerified = false;

        var stop = await harness.Coordinator.StopAsync(force: false, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, stop.Outcome);
        AssertEx.Equal(VllmServerPhase.StopUnverified, harness.Coordinator.State.Phase);
        AssertEx.True(harness.Gate.Holders.Contains(GpuWorkKind.VllmServer), "Exclusive work still refuses, naming vLLM.");
        AssertEx.False(await harness.Broker.WaitForReleaseAsync(TimeSpan.FromSeconds(30), CancellationToken.None), "An unconfirmed server never reports released.");
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        AssertEx.Equal(VllmServerStartFailure.AlreadyRunning, refused.Failure);

        harness.Supervisor.StopVerified = true;
        AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);

        await AssertReleasedAsync(harness);
        AssertEx.Equal("1,1", string.Join(',', harness.Supervisor.Stops), "The second Stop retried the kill of the same generation.");
    }

    [Test]
    public async Task AnUnverifiedExit_KeepsTheGate_AndFailsTheConnectClosed()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await using var lease = await harness.AcquireReadyAsync();

        harness.Supervisor.RaiseExit(lease.Generation, verified: false);

        AssertEx.Equal(VllmServerPhase.StopUnverified, harness.Coordinator.State.Phase);
        AssertEx.True(harness.Gate.Holders.Contains(GpuWorkKind.VllmServer));
        _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(async () => await harness.Coordinator.ConnectAsync(lease.Generation, CancellationToken.None));
        AssertEx.Contains(harness.Coordinator.State.LastFailure, "exited unexpectedly");
    }

    [Test]
    public async Task ALateExitCallback_FromAnEarlierGeneration_IsIgnored()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync()).DisposeAsync();
        AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);
        await using var second = await harness.AcquireReadyAsync();

        harness.Supervisor.RaiseExit(generation: 1, verified: true);

        AssertEx.Equal(2L, second.Generation);
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);
        AssertEx.Equal(2L, harness.Coordinator.CurrentGeneration);
        AssertEx.True(harness.Gate.Holders.Contains(GpuWorkKind.VllmServer), "Generation 1's exit released nothing of generation 2's.");
        AssertEx.Null(harness.Coordinator.State.LastFailure);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task InvalidPolicyFromAnotherHost_RefusesWarmGrantsAndDrainsTheUnusableServer(bool inFlight)
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();
        if (!inFlight)
        {
            await lease.DisposeAsync();
        }

        await File.WriteAllTextAsync(Path.Combine(harness.Runtime.RuntimeCacheRoot, "vllm-catalog.json"), "{");
        var refusal = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        AssertEx.Contains(refusal.Message, "trusted state");
        if (inFlight)
        {
            AssertEx.Empty(harness.Supervisor.Stops);
            await lease.DisposeAsync();
        }

        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Phase == VllmServerPhase.Stopped, TestBudgets.Contended, "The server did not drain.");
        AssertEx.Equal("1", string.Join(',', harness.Supervisor.Stops));
        await AssertReleasedAsync(harness);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidPolicyFromAnotherHost_DrainsWithoutWaitingForAnotherCaller(bool duringTurn)
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();
        if (!duringTurn)
        {
            await lease.DisposeAsync();
        }

        await File.WriteAllTextAsync(Path.Combine(harness.Runtime.RuntimeCacheRoot, "vllm-catalog.json"), "{");
        if (duringTurn)
        {
            harness.Clock.Advance(VllmServerCoordinator.IdlePolicyInterval);
            AssertEx.Empty(harness.Supervisor.Stops);
            await lease.DisposeAsync();
        }

        harness.Clock.Advance(VllmServerCoordinator.IdlePolicyInterval);
        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Phase == VllmServerPhase.Stopped,
            TestBudgets.Contended, "A remote policy refusal retained the idle GPU.");
        await AssertReleasedAsync(harness);
    }

    [Test]
    public async Task InvalidPolicyWhileLoading_RefusesAndDrainsAtReady()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        harness.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The start never spawned.");
        await File.WriteAllTextAsync(Path.Combine(harness.Runtime.RuntimeCacheRoot, "vllm-catalog.json"), "{");
        harness.Supervisor.StartGate.SetResult();
        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => request.WaitAsync(TestBudgets.Contended));
        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Phase == VllmServerPhase.Stopped, TestBudgets.Contended, "The server did not drain.");
        await AssertReleasedAsync(harness);
    }

    [Test]
    public async Task TheIdleTimer_StopsAServerNobodyHolds_AndALeaseDisarmsIt()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();

        harness.Clock.Advance(VllmServerCoordinator.DefaultIdleTimeout * 2);
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase, "A held server never idles out.");
        AssertEx.Equal(0, harness.Clock.ArmedTimerCount);

        await lease.DisposeAsync();
        AssertEx.Equal(1, harness.Clock.ArmedTimerCount);
        harness.Clock.Advance(VllmServerCoordinator.DefaultIdleTimeout - TimeSpan.FromMinutes(1));
        AssertEx.Empty(harness.Supervisor.Stops);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));

        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Phase == VllmServerPhase.Stopped, TestBudgets.Contended, "The idle server did not stop.");
        AssertEx.Equal("1", string.Join(',', harness.Supervisor.Stops));
        await AssertReleasedAsync(harness);
    }

    /// <summary>Every stop the coordinator begins says why, for which model and generation: a switch, the idle timeout and the operator's Stop.</summary>
    [Test]
    public async Task EachStop_LogsItsReason_ModelAndGeneration()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync()).DisposeAsync();

        await (await harness.AcquireReadyAsync(VllmCoordinatorHarness.Other.Id)).DisposeAsync();
        harness.Clock.Advance(VllmServerCoordinator.DefaultIdleTimeout);
        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Phase == VllmServerPhase.Stopped, TestBudgets.Contended, "The idle server did not stop.");
        await (await harness.AcquireReadyAsync()).DisposeAsync();
        AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);

        var stops = harness.Logger.Entries.Where(static entry => entry.Level == LogLevel.Information && entry.Message.StartsWith("Stopping the vLLM server", StringComparison.Ordinal))
                           .Select(static entry => entry.Message)
                           .ToArray();
        AssertEx.Equal(3, stops.Length, string.Join(" | ", stops));
        AssertEx.Contains(stops[0], $"for {EntryId} (generation 1): a turn asked for {VllmCoordinatorHarness.Other.Id}");
        AssertEx.Contains(stops[1], $"for {VllmCoordinatorHarness.Other.Id} (generation 2): it was idle for");
        AssertEx.Contains(stops[2], $"for {EntryId} (generation 3): the operator stopped it");
    }

    [Test]
    public async Task TheOperatorStop_IsRefusedWhileLeased_UnlessForced()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();

        var refused = await harness.Coordinator.StopAsync(force: false, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, refused.Outcome);
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);

        AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Coordinator.StopAsync(force: true, CancellationToken.None)).Outcome);
        await AssertReleasedAsync(harness);
        await lease.DisposeAsync();
        AssertEx.Equal(VllmServerPhase.Stopped, harness.Coordinator.State.Phase, "A lease of a stopped generation gives back nothing.");
    }

    /// <summary>A delete or edit stops only an idle server, and the stop logs the caller's reason.</summary>
    [Test]
    public async Task ADeleteOrEdit_StopsAnIdleServer_WithItsReason_AndIsRefusedWhileATurnHoldsIt()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var lease = await harness.AcquireReadyAsync();

        AssertEx.False(await harness.Coordinator.TryStopServingAsync(EntryId, IVllmModelServingStopper.EditReason, CancellationToken.None));
        AssertEx.True(await harness.Coordinator.TryStopServingAsync(VllmCoordinatorHarness.Other.Id, IVllmModelServingStopper.EditReason, CancellationToken.None),
            "Another model is not served.");

        await lease.DisposeAsync();
        AssertEx.True(await harness.Coordinator.TryStopServingAsync(EntryId, IVllmModelServingStopper.EditReason, CancellationToken.None));
        await AssertReleasedAsync(harness);
        var stop = harness.Logger.Entries.Single(static entry => entry.Level == LogLevel.Information && entry.Message.StartsWith("Stopping the vLLM server", StringComparison.Ordinal));
        AssertEx.Contains(stop.Message, $"for {EntryId} (generation 1): {IVllmModelServingStopper.EditReason}.");
    }

    /// <summary>
    ///     A runtime update that died after renaming its tree in and before its record write: the first status and the first
    ///     start after it, with no install between, read repair required and spawn nothing.
    /// </summary>
    [Test]
    public async Task AfterASwapThatDiedBeforeItsRecordWrite_StatusIsRepairRequired_AndAStartSpawnsNothing()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var layout = harness.Runtime.Layout;
        var committed = await File.ReadAllBytesAsync(layout.StatePath);
        using (var updating = harness.Runtime.Restart())
        {
            _ = await updating.InstallToCompletionAsync();
        }

        // The crash state: the update's tree is live, a parked tree waits, and the record still names the first installation.
        _ = Directory.CreateDirectory(layout.BackupDirectory);
        await File.WriteAllBytesAsync(layout.StatePath, committed);

        var status = harness.Runtime.Service.GetStatus();
        AssertEx.False(status.InterpreterPresent, "The live tree is not the one the record names.");
        AssertEx.Equal(VllmRuntimeState.RepairRequired, VllmFacade.Classify(harness.Runtime.Report, status));
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None).WaitAsync(TestBudgets.Contended));
        AssertEx.Equal(VllmServerStartFailure.Refused, refused.Failure);
        AssertEx.Empty(harness.Supervisor.Starts);
    }

    /// <summary>
    ///     A live tree whose identity record exists but cannot be parsed names no installation: without a parked backup it is
    ///     still not taken for a tree from before the record existed, so the status reads repair required and a start spawns nothing.
    /// </summary>
    [Test]
    public async Task AMalformedLiveTreeIdentity_WithoutABackup_IsRepairRequired_AndAStartSpawnsNothing()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var layout = harness.Runtime.Layout;
        AssertEx.False(Directory.Exists(layout.BackupDirectory));
        await File.WriteAllTextAsync(layout.TreeStatePath, "{ not json");

        var status = harness.Runtime.Service.GetStatus();

        AssertEx.False(status.InterpreterPresent, "A malformed tree record was taken for a legacy tree.");
        AssertEx.Equal(VllmRuntimeState.RepairRequired, VllmFacade.Classify(harness.Runtime.Report, status));
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None).WaitAsync(TestBudgets.Contended));
        AssertEx.Equal(VllmServerStartFailure.Refused, refused.Failure);
        AssertEx.Empty(harness.Supervisor.Starts);
    }

    /// <summary>
    ///     A forced Stop that lands after the process came up but before the coordinator published it: that process is
    ///     stopped, never served, and the Stop reports it gone once the teardown is verified.
    /// </summary>
    [Test]
    public async Task AForcedStop_BetweenTheProcessReadyAndItsPublication_StopsThatProcess()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        Task<VllmActionResult>? stop = null;

        // The supervisor's last step before it returns success: the stop decision falls inside the window.
        harness.Supervisor.AtReady = () => stop ??= harness.Coordinator.StopAsync(force: true, CancellationToken.None);

        var waiter = harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);

        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => waiter.WaitAsync(TestBudgets.Contended));
        var stopped = await AssertEx.NotNull(stop).WaitAsync(TestBudgets.Contended);
        AssertEx.Equal(VllmActionOutcome.Completed, stopped.Outcome, stopped.Message);
        AssertEx.Equal(1L, harness.Supervisor.Stops.Single(), "The process that came up was not stopped.");
        await AssertReleasedAsync(harness);
    }

    [Test]
    public async Task ADriverChange_HidesTheProofAndRefusesWarmLeasesAndSendsUntilTheExactEnvironmentReturns()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await using var lease = await harness.AcquireReadyAsync();
        var original = harness.Runtime.Report;
        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = VllmRuntimeHarness.GpuUuid,
                ComputeCapability = "12.0",
                MemoryTotalMiB = 32607,
                DriverVersion = "621.47"
            }
        };
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Empty(harness.Store.ListOffered());
        AssertEx.False(harness.Coordinator.TryAcquireReady(EntryId, out _));
        AssertEx.Null(harness.Store.ServingDescriptorOrNull(EntryId));
        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(async () => await harness.Coordinator.ConnectAsync(lease.Generation, CancellationToken.None));

        harness.Runtime.Report = original;
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        await using var restored = await harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);
        AssertEx.Equal(lease.Generation, restored.Generation);
    }

    [Test]
    public async Task ConnectAsync_RefusesAGenerationThatIsNotTheReadyOne()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await using var lease = await harness.AcquireReadyAsync();

        _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(async () => await harness.Coordinator.ConnectAsync(lease.Generation + 1, CancellationToken.None));
    }

    [Test]
    public async Task TheLaunchRequest_IsTheCatalogEntryOnTheProbedCard()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();

        await using var lease = await harness.AcquireReadyAsync();

        var request = harness.Supervisor.LastRequest!;
        AssertEx.Equal(EntryId, request.ServedModelName);
        AssertEx.Equal(VllmCoordinatorHarness.Entry.MaxModelLen, request.MaxModelLength);
        AssertEx.Equal(VllmRuntimeHarness.SupportedReport().Gpu!.MemoryTotalMiB, request.GpuMemoryTotalMiB);
        AssertEx.Equal("qwen3_coder", request.ToolCallParser);
        AssertEx.True(request.EnableAutoToolChoice);
        AssertEx.Equal(VllmServerSwitches.DisableFlashInferAutotune, request.Switches);
        AssertEx.Equal(harness.Store.ResolveServingDirectory(EntryId), request.ModelDirectory);
    }

    /// <summary>
    ///     A cold start with the models root gone, an offline volume: refused offline, and the refusal's own rescan stops offering the
    ///     model at once, not at a later status poll or record write.
    /// </summary>
    [Test]
    public async Task AColdStartWithTheModelsRootGone_IsRefusedOffline_AndTheStoreStopsOfferingTheModel()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var key = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(EntryId, CancellationToken.None));
        await harness.Store.RecordVerificationAsync(EntryId, key, budgetSupported: false, CancellationToken.None);
        AssertEx.True(harness.Store.ListOffered().Any(model => model.WireId == EntryId), "The verified model was not offered.");
        Directory.Delete(harness.Store.Root, recursive: true);

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        AssertEx.Equal(VllmModelStore.ModelsOffline, refused.Message);
        AssertEx.False(harness.Store.ListOffered().Any(model => model.WireId == EntryId), "The store kept offering a model whose root is offline.");
        AssertEx.False(Directory.Exists(harness.Store.Root), "The refused start created the models root.");
    }

    /// <summary>
    ///     An edit back to the same settings (A → B → A) cleared the pass, not the key; a Verify starts G under that key. A send that
    ///     knew the key is refused at the join, while G loads: the grant reads the stored pass, never a caller's key.
    /// </summary>
    [Test]
    public async Task ASendJoiningAVerificationStart_AfterAnEditClearedThePass_IsRefusedAtTheJoin()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var keyBefore = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(EntryId, CancellationToken.None));
        await ClearPassAsync(harness, EntryId);
        harness.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var verification = harness.Coordinator.AcquireForVerificationAsync(EntryId, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The verification start never spawned.");
        // The start stays held, so only a refusal at the join can end this send.
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None).WaitAsync(TestBudgets.Contended));
        var leasesWhileLoading = harness.Coordinator.State.Leases;
        harness.Supervisor.StartGate.SetResult();
        await using var probe = await verification.WaitAsync(TestBudgets.Contended);

        AssertEx.Contains(refused.Message, "Verify this model");
        AssertEx.Equal(1, leasesWhileLoading, "The refused send was counted on the start.");
        AssertEx.Equal(keyBefore, probe.LaunchKey, "The probed generation runs the launch the cleared pass was for.");
        AssertEx.Equal(1, harness.Coordinator.State.Leases);
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
    }

    /// <summary>A send while the records file cannot be read is refused with that records error, not a verify the operator already did.</summary>
    [Test]
    public async Task ASendWhileTheRecordsCannotBeRead_IsRefusedWithTheRecordsError()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await File.WriteAllTextAsync(harness.RecordsPath, "{ not json");
        await harness.Store.ReconcileAsync(CancellationToken.None);
        var recordsError = AssertEx.NotNull(harness.Store.GetStatus().RecordsError);

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        AssertEx.Equal(recordsError, refused.Message);
        AssertEx.Empty(harness.Supervisor.Starts);
    }

    /// <summary>A hand-sent id of a model with no stored pass: refused in memory, before a lock, a probe, a drain or a start.</summary>
    [Test]
    public async Task AnUnverifiedModel_IsRefused_AndStartsNothing()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync(verified: false);

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        AssertEx.Contains(refused.Message, "Verify this model");
        AssertEx.Empty(harness.Supervisor.Starts);
        AssertEx.Null(harness.Coordinator.State.LastFailure, "A refused unverified send is not a start failure of the runtime.");
        await AssertReleasedAsync(harness);
    }

    /// <summary>
    ///     The harness's own lease helper, the one every consumer class uses: an unverified seed is refused, so its verified default
    ///     cannot hide a coordinator that stopped checking; the default seeds each model's pass at its current key.
    /// </summary>
    [Test]
    public async Task TheHarness_RefusesAnUnverifiedSeed_AndSeedsEachModelAtItsCurrentKey()
    {
        await using (var unverified = await VllmCoordinatorHarness.CreateAsync(verified: false))
        {
            var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => unverified.AcquireReadyAsync());

            AssertEx.Contains(refused.Message, "Verify this model");
            AssertEx.Empty(unverified.Supervisor.Starts);
        }

        await using var verified = await VllmCoordinatorHarness.CreateAsync();
        foreach (var entry in verified.Catalog)
        {
            AssertEx.Equal(AssertEx.NotNull(await verified.Store.CurrentVerificationKeyAsync(entry.Id, CancellationToken.None)),
                verified.Store.VerifiedLaunchKeyOrNull(entry.Id), entry.Id);
        }
    }

    /// <summary>
    ///     A verified model starts for a send, a second send joins, and the pass is cleared before the process answers: both waiters,
    ///     the initiator included, are refused at Ready, not only a check made before the start.
    /// </summary>
    [Test]
    public async Task APassClearedWhileAServingStartLoads_RefusesTheInitiatorAndTheJoinerAtReady()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        harness.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initiator = harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The start never spawned.");
        var joiner = harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.Coordinator.State.Leases == 2, TestBudgets.Contended, "The second send did not join.");

        await ClearPassAsync(harness, EntryId);
        harness.Supervisor.StartGate.SetResult();

        AssertEx.Contains((await AssertEx.ThrowsAsync<VllmServerStartException>(() => initiator.WaitAsync(TestBudgets.Contended))).Message, "Verify this model");
        AssertEx.Contains((await AssertEx.ThrowsAsync<VllmServerStartException>(() => joiner.WaitAsync(TestBudgets.Contended))).Message, "Verify this model");
        AssertEx.Equal(0, harness.Coordinator.State.Leases);
        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase, "The process stays up for its idle timeout; only the grants were refused.");
    }

    /// <summary>A forced Stop while a cold start's preflight runs succeeds, and that preflight never starts a server; a plain Stop is refused as busy.</summary>
    [Test]
    public async Task AForcedStopDuringAColdStartPreflight_LeavesNoStart()
    {
        using var hold = new ManualResetEventSlim(initialState: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await VllmCoordinatorHarness.CreateAsync(coordinatorRuntime: real => HeldStatus(real, entered, hold));
        var acquire = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await entered.Task.WaitAsync(TestBudgets.Contended);

        // The card shows the preflight as its model starting, held, so it offers the Stop that confirms a force.
        var preparing = harness.Coordinator.State;
        var plain = await harness.Coordinator.StopAsync(force: false, CancellationToken.None);
        var forced = await harness.Coordinator.StopAsync(force: true, CancellationToken.None);
        var afterStop = harness.Coordinator.State.Phase;
        hold.Set();
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => acquire.WaitAsync(TestBudgets.Contended));

        AssertEx.Equal(VllmServerPhase.Starting, preparing.Phase);
        AssertEx.Equal(EntryId, preparing.ModelId);
        AssertEx.Equal(1, preparing.Leases);
        AssertEx.True(preparing.StartedAtUtc.HasValue, "The card times the start from it.");
        AssertEx.Equal(VllmServerPhase.Stopped, afterStop);
        AssertEx.Equal(VllmActionOutcome.Busy, plain.Outcome);
        AssertEx.Equal(VllmActionOutcome.Completed, forced.Outcome, forced.Message);
        AssertEx.Contains(refused.Message, "stopped");
        AssertEx.Empty(harness.Supervisor.Starts);
        await AssertReleasedAsync(harness);
    }

    /// <summary>
    ///     A request that waited on another caller's preflight, which then began its start, is refused once a forced Stop ends that
    ///     start: it entered before the Stop, so it never starts a replacement.
    /// </summary>
    [Test]
    public async Task ARequestWaitingOnACompletedPreflight_IsRefusedAfterAForcedStop_AndStartsNoReplacement()
    {
        using var hold = new ManualResetEventSlim(initialState: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await VllmCoordinatorHarness.CreateAsync(coordinatorRuntime: real => HeldStatus(real, entered, hold),
            beforeSettlingWait: async preflightDone =>
            {
                waiting.TrySetResult();
                await preflightDone;
                settled.TrySetResult();
                await proceed.Task;
            });
        harness.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await entered.Task.WaitAsync(TestBudgets.Contended);
        var second = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await waiting.Task.WaitAsync(TestBudgets.Contended);

        // The preflight hands over to a Starting generation and ends; the Stop then sees only that start.
        hold.Set();
        await settled.Task.WaitAsync(TestBudgets.Contended);
        await AssertEx.EventuallyAsync(() => harness.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The begun start never reached the supervisor.");
        var forced = await harness.Coordinator.StopAsync(force: true, CancellationToken.None).WaitAsync(TestBudgets.Contended);
        harness.Supervisor.StartGate = null;
        proceed.SetResult();
        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => first.WaitAsync(TestBudgets.Contended));
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => second.WaitAsync(TestBudgets.Contended));

        AssertEx.Equal(VllmActionOutcome.Completed, forced.Outcome, forced.Message);
        AssertEx.Contains(refused.Message, "stopped");
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
        await AssertReleasedAsync(harness);
    }

    /// <summary>A request made after a forced Stop of a preflight, while that preflight still winds down, waits it out and then starts normally.</summary>
    [Test]
    public async Task ARequestAfterAForcedStopOfAPreflight_StartsNormally()
    {
        using var hold = new ManualResetEventSlim(initialState: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await VllmCoordinatorHarness.CreateAsync(coordinatorRuntime: real => HeldStatus(real, entered, hold),
            beforeSettlingWait: _ =>
            {
                waiting.TrySetResult();
                return Task.CompletedTask;
            });
        var stopped = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await entered.Task.WaitAsync(TestBudgets.Contended);
        AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Coordinator.StopAsync(force: true, CancellationToken.None)).Outcome);

        var later = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await waiting.Task.WaitAsync(TestBudgets.Contended);
        hold.Set();
        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => stopped.WaitAsync(TestBudgets.Contended));
        await using var lease = await later.WaitAsync(TestBudgets.Contended);

        AssertEx.Equal(harness.Coordinator.CurrentGeneration, lease.Generation);
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
    }

    /// <summary>A generation force-stopped after it became ready but before a waiter took the lock grants that waiter no lease, serving or verifying.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AGenerationStoppedBetweenReadyAndTheGrant_GrantsNoLease(bool serving)
    {
        VllmCoordinatorHarness? rig = null;
        var stops = 0;
        await using var harness = await VllmCoordinatorHarness.CreateAsync(beforeReadyGrant: async () =>
        {
            if (Interlocked.Exchange(ref stops, 1) == 0)
            {
                AssertEx.Equal(VllmActionOutcome.Completed, (await rig!.Coordinator.StopAsync(force: true, CancellationToken.None)).Outcome);
            }
        });
        rig = harness;

        var acquire = serving
            ? harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None)
            : harness.Coordinator.AcquireForVerificationAsync(EntryId, CancellationToken.None);
        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => acquire.WaitAsync(TestBudgets.Contended));

        AssertEx.Contains(refused.Message, "stopped");
        AssertEx.Equal(1, Volatile.Read(ref stops), "The barrier never ran.");
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
        await AssertReleasedAsync(harness);
    }

    /// <summary>A load test's generation of an unverified model serves nothing until the pass of its own key is recorded, then the same one serves.</summary>
    [Test]
    public async Task ALoadTestGeneration_ServesOnlyOnceItsOwnKeyIsRecorded()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync(verified: false);
        await using var probe = await harness.Coordinator.AcquireForVerificationAsync(EntryId, CancellationToken.None).WaitAsync(TestBudgets.Contended);

        _ = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await harness.Store.RecordVerificationAsync(EntryId, AssertEx.NotNull(probe.LaunchKey), budgetSupported: false, CancellationToken.None);
        await using var served = await harness.AcquireReadyAsync();

        AssertEx.Equal(probe.Generation, served.Generation);
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
    }

    /// <summary>
    ///     Another model's idle server stays when the request is refused for a reason of its own: no stored pass, a pass under another
    ///     key, a model lock held by its download, or a fresh GPU probe that refuses it. The refusal comes before any drain.
    /// </summary>
    [Test]
    [Arguments("unverified")]
    [Arguments("stale key")]
    [Arguments("model lock held")]
    [Arguments("fresh GPU probe refuses")]
    public async Task ARefusalOfTheTargetsOwn_NeverDrainsAnotherModelsIdleServer(string reason)
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var target = VllmCoordinatorHarness.Other.Id;
        await (await harness.AcquireReadyAsync()).DisposeAsync();
        var resident = harness.Coordinator.CurrentGeneration;
        IDisposable? heldLock = null;
        switch (reason)
        {
            case "unverified":
                await ClearPassAsync(harness, target);
                break;
            case "stale key":
                await harness.Store.RecordVerificationAsync(target, "a-key-of-an-earlier-launch", budgetSupported: false, CancellationToken.None);
                break;
            case "model lock held":
                heldLock = AssertEx.NotNull(await harness.Store.AcquireModelLockOrNullAsync(target, TimeSpan.Zero, CancellationToken.None));
                break;
            default:
                // The cached GPU still fits; only the start's own fresh probe sees the card that cannot serve it.
                harness.Runtime.Report = VllmRuntimeHarness.UnsatisfiedReport(supported: false, VllmRuntimePrerequisiteKeys.Platform, "No supported GPU.");
                break;
        }

        using (heldLock)
        {
            var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(target, CancellationToken.None));
            if (reason == "model lock held")
            {
                AssertEx.Equal(VllmServerStartFailure.Busy, refused.Failure);
            }
        }

        if (reason == "fresh GPU probe refuses")
        {
            AssertEx.False(harness.Coordinator.TryAcquireReady(EntryId, out _), "The failed probe must hide the offer.");
            harness.Runtime.Report = VllmRuntimeHarness.SupportedReport();
            _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        }

        AssertEx.Empty(harness.Supervisor.Stops, "The resident server was drained for a request that could not be served.");
        AssertEx.Equal(resident, harness.Coordinator.CurrentGeneration);
        await using var lease = await harness.AcquireReadyAsync();
        AssertEx.Equal(resident, lease.Generation);
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RevocationBeforeOrDuringPreflight_ReportsPolicyInsteadOfContention(bool lockDenied)
    {
        const string reason = "This installation was revoked.";
        await using var harness = await VllmCoordinatorHarness.CreateAsync(coordinatorRuntime: real =>
        {
            var runtime = Substitute.For<IVllmRuntimeService>();
            runtime.AcquireUseLockOrNull().Returns(_ => lockDenied ? null : real.AcquireUseLockOrNull());
            runtime.GetStatus().Returns(_ => new VllmRuntimeStatus
            {
                Phase = VllmRuntimePhase.Ready,
                Installed = real.GetStatus().Installed,
                InterpreterPresent = false,
                IsRunning = false,
                BlockedReason = reason,
                LogLines = [],
                Mismatches = [],
                SanitizedError = null,
                StartedAtUtc = null,
                CompletedAtUtc = null
            });
            return runtime;
        });

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        AssertEx.Equal(VllmServerStartFailure.Refused, refused.Failure);
        AssertEx.Equal(reason, refused.Message);
        AssertEx.Empty(harness.Supervisor.Starts);
    }

    /// <summary>The preflight's runtime status read is outside the coordinator's lock: while it is held, an unrelated lease is granted and given back.</summary>
    [Test]
    public async Task ARuntimeStatusReadHeldDuringAPreflight_DoesNotBlockAnUnrelatedLeaseAndRelease()
    {
        using var hold = new ManualResetEventSlim(initialState: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await VllmCoordinatorHarness.CreateAsync(coordinatorRuntime: real =>
        {
            var runtime = Substitute.For<IVllmRuntimeService>();
            runtime.AcquireUseLockOrNull().Returns(_ => real.AcquireUseLockOrNull());
            runtime.GetStatus().Returns(_ =>
            {
                if (!hold.IsSet)
                {
                    AssertEx.True(entered.TrySetResult(), "An unrelated lease or release read status during the held preflight.");
                    AssertEx.True(hold.Wait(TestBudgets.Contended), "An unrelated request stalled while preflight was held.");
                }

                return real.GetStatus();
            });
            return runtime;
        });
        await (await harness.AcquireReadyAsync()).DisposeAsync();
        var resident = harness.Coordinator.CurrentGeneration;
        hold.Reset();

        var other = Task.Run(() => harness.Coordinator.AcquireAsync(VllmCoordinatorHarness.Other.Id, CancellationToken.None));
        try
        {
            await entered.Task.WaitAsync(TestBudgets.Contended);
            var lease = await harness.AcquireReadyAsync();
            await lease.DisposeAsync().AsTask().WaitAsync(TestBudgets.Contended);

            AssertEx.False(other.IsCompleted, "The other model's preflight finished before its status read was released.");
            AssertEx.Equal(resident, lease.Generation);
            AssertEx.Equal(0, harness.Coordinator.State.Leases);
        }
        finally
        {
            hold.Set();
        }

        await using var switched = await other.WaitAsync(TestBudgets.Contended);
        AssertEx.NotEqual(resident, switched.Generation);
    }

    /// <summary>Two cold sends of one model while the first one's preflight runs: the second waits for it and joins its start.</summary>
    [Test]
    public async Task TwoColdSendsOfOneModel_ShareOneStart()
    {
        using var hold = new ManualResetEventSlim(initialState: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await VllmCoordinatorHarness.CreateAsync(coordinatorRuntime: real =>
        {
            var runtime = Substitute.For<IVllmRuntimeService>();
            runtime.AcquireUseLockOrNull().Returns(_ => real.AcquireUseLockOrNull());
            runtime.GetStatus().Returns(_ =>
            {
                entered.TrySetResult();
                hold.Wait(TestBudgets.Contended);
                return real.GetStatus();
            });
            return runtime;
        });

        var first = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        await entered.Task.WaitAsync(TestBudgets.Contended);
        var second = Task.Run(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));
        hold.Set();
        await using var a = await first.WaitAsync(TestBudgets.Contended);
        await using var b = await second.WaitAsync(TestBudgets.Contended);

        AssertEx.Equal(a.Generation, b.Generation);
        AssertEx.Equal(1, harness.Supervisor.Starts.Count);
        AssertEx.Equal(2, harness.Coordinator.State.Leases);
    }

    /// <summary>The Ready-only lease prompt tokens take: granted on the verified model's ready generation, which it holds like any lease.</summary>
    [Test]
    public async Task TryAcquireReady_OnTheVerifiedModelsReadyGeneration_HoldsItLikeALease()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync()).DisposeAsync();

        var granted = harness.Coordinator.TryAcquireReady(EntryId, out var lease);

        await using (lease)
        {
            AssertEx.True(granted);
            AssertEx.Equal(1L, AssertEx.NotNull(lease).Generation);
            AssertEx.Equal(1, harness.Coordinator.State.Leases);
        }

        AssertEx.Equal(0, harness.Coordinator.State.Leases);
        AssertEx.Equal("1", string.Join(',', harness.Supervisor.Starts), "Nothing started beyond the generation that was already up.");
    }

    /// <summary>A verified model whose server is stopped: refused, and nothing starts (fails on v4's endpoint path, which cold-starts it).</summary>
    [Test]
    public async Task TryAcquireReady_OnAVerifiedButStoppedModel_IsRefused_AndStartsNothing()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();

        AssertEx.False(harness.Coordinator.TryAcquireReady(EntryId, out _));

        AssertEx.Empty(harness.Supervisor.Starts);
        AssertEx.Equal(VllmServerPhase.Stopped, harness.Coordinator.State.Phase);
    }

    /// <summary>Another model's server idle and Ready: refused, never drained (fails on v4's endpoint path, which stops it to start this one).</summary>
    [Test]
    public async Task TryAcquireReady_WhileAnotherModelIsIdleAndReady_IsRefused_AndDrainsNothing()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await (await harness.AcquireReadyAsync(VllmCoordinatorHarness.Other.Id)).DisposeAsync();

        AssertEx.False(harness.Coordinator.TryAcquireReady(EntryId, out _));

        AssertEx.Empty(harness.Supervisor.Stops);
        AssertEx.Equal("1", string.Join(',', harness.Supervisor.Starts));
        AssertEx.Equal(VllmCoordinatorHarness.Other.Id, harness.Coordinator.State.ModelId);
        AssertEx.Equal(1L, harness.Coordinator.CurrentGeneration);
    }

    /// <summary>The model's own ready generation, started by its load test before any pass was stored: refused, since its launch is not verified.</summary>
    [Test]
    public async Task TryAcquireReady_OnAnUnverifiedGeneration_IsRefused()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync(verified: false);
        await (await harness.Coordinator.AcquireForVerificationAsync(EntryId, CancellationToken.None).WaitAsync(TestBudgets.Contended)).DisposeAsync();

        AssertEx.False(harness.Coordinator.TryAcquireReady(EntryId, out _));

        AssertEx.Equal(VllmServerPhase.Ready, harness.Coordinator.State.Phase);
        AssertEx.Equal(0, harness.Coordinator.State.Leases);
    }

    /// <summary>Clears the stored pass under the model lock, as a failed verify or a settings edit does.</summary>
    private static async Task ClearPassAsync(VllmCoordinatorHarness harness, string modelId)
    {
        using var modelLock = AssertEx.NotNull(await harness.Store.AcquireModelLockOrNullAsync(modelId, TimeSpan.Zero, CancellationToken.None));
        await harness.Store.RecordVerificationFailureAsync(modelId, "Chat: the model answered with no text.", CancellationToken.None);
    }

    /// <summary>The coordinator's runtime view with its status read held at <paramref name="hold" /> once <paramref name="entered" /> is signalled: a cold start's preflight in flight.</summary>
    private static IVllmRuntimeService HeldStatus(IVllmRuntimeService real, TaskCompletionSource entered, ManualResetEventSlim hold)
    {
        var runtime = Substitute.For<IVllmRuntimeService>();
        runtime.AcquireUseLockOrNull().Returns(_ => real.AcquireUseLockOrNull());
        runtime.GetStatus().Returns(_ =>
        {
            entered.TrySetResult();
            hold.Wait(TestBudgets.Contended);
            return real.GetStatus();
        });
        return runtime;
    }

    private static async Task AssertReleasedAsync(VllmCoordinatorHarness harness)
    {
        // The holds go back just after the phase moves, outside the coordinator's lock.
        await AssertEx.EventuallyAsync(() => harness.BrokerIsEmpty() && !harness.UseLockHeld(), TestBudgets.Contended,
            "The tenant registration, the gate hold or the use lock was not given back.");
        AssertEx.False(harness.UseLockHeld(), "The runtime use lock was not given back.");
        AssertEx.Equal(default(ResourceFootprint), harness.Ledger.Reserved, "A reservation was left booked.");
        AssertEx.False(harness.LoadAdmission.IsHeld, "The load ticket was left held.");
        AssertEx.Equal(VllmServerPhase.Stopped, harness.Coordinator.State.Phase);
    }
}
