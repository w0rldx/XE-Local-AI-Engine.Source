namespace XE_Local_AI_Engine.Tests.Vllm;

using Microsoft.Extensions.Logging;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.ExternalProviders;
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
    ///     A cold start with the models root gone, an offline volume: refused offline, and the refusal's own rescan drops the model
    ///     from the registry at once, not at a later status poll or record write.
    /// </summary>
    [Test]
    public async Task AColdStartWithTheModelsRootGone_IsRefusedOffline_AndTheRegistryStopsOfferingTheModel()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var key = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(EntryId, CancellationToken.None));
        await harness.Store.RecordVerificationAsync(EntryId, key, budgetSupported: false, CancellationToken.None);
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(), harness.Store);
        harness.Registry = registry;
        var modelId = ManagedExternalTestData.ModelIdFor(EntryId);
        AssertEx.NotNull(await registry.FindRegistrationAsync(modelId, CancellationToken.None), "The verified model was not offered.");
        Directory.Delete(harness.Store.Root, recursive: true);

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => harness.Coordinator.AcquireAsync(EntryId, CancellationToken.None));

        AssertEx.Equal(VllmModelStore.ModelsOffline, refused.Message);
        AssertEx.Null(await registry.FindRegistrationAsync(modelId, CancellationToken.None), "The registry kept offering a model whose root is offline.");
        AssertEx.False(Directory.Exists(harness.Store.Root), "The refused start created the models root.");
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
