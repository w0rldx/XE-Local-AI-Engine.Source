namespace XE_Local_AI_Engine.Tests.Images;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Hubs;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Common;
using XE_Local_AI_Engine.Client.Services.Common.Implementation;
using XE_Local_AI_Engine.Client.Services.Images;
using XE_Local_AI_Engine.Client.Services.Images.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Capacity;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Behavioral tests for the image-job coordinator: queued persistence, serialize-to-one-running, both cancel modes,
///     the persist-before-succeed ordering, and the hub's late-subscriber replay.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ImageJobCoordinatorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task EnqueueAsync_WhenValid_PersistsQueuedAndBuffersInitialEvent()
    {
        using var harness = Harness.Create(blockRuntime: true);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("a queued job prompt"), CancellationToken.None);

        // The queued row is persisted before EnqueueAsync returns, and the FIRST buffered replay event is Queued (seq 0)
        // regardless of any later transition the detached worker makes.
        var buffered = harness.Coordinator.SnapshotBufferedEvents(jobId);
        AssertEx.NotEmpty(buffered);
        var first = buffered[0];
        AssertEx.Equal(ImageJobStatus.Queued.ToString(), first.Phase);
        AssertEx.Equal(expected: 0L, first.Seq);
        AssertEx.Equal(jobId, first.JobId);
        // The job's own pushes reach only its group, so this one broadcast is how a feed that never saw it learns of it.
        await harness.JobCreated.Received(1).PublishCreatedAsync(CreatedJobKind.ImageJob, jobId, Arg.Any<CancellationToken>());

        harness.Runtime.Release();
    }

    /// <summary>
    ///     A training run owns the whole GPU. The job takes its shared gate admission after the generation slot and
    ///     HOLDS it through generation, so a refusal fails the job before the runtime is ever called.
    /// </summary>
    [Test]
    public async Task RunJob_WhileAnExclusiveGpuHolderOwnsTheNode_FailsWithoutCallingTheRuntime()
    {
        var gate = new GpuWorkGate();
        AssertEx.Succeeded(gate.TryBeginExclusive(GpuWorkKind.TrainingRun, out var held), "A training run holds the node.");
        using var heldScope = held;
        using var harness = Harness.Create(blockRuntime: false, gpuWorkGate: gate);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("while training"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);
        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.TrainingRunning, ImageJobCoordinator.GpuBusyMessage);
        AssertEx.Equal(expected: 0, harness.Runtime.CallCount, "The runtime must not be called while a run holds the GPU.");
    }

    /// <summary>An idle Model Lab worker is not busy work: the refusal evicts it, the job waits it out once and generates.</summary>
    [Test]
    public async Task RunJob_WhileAnIdleModelLabWorkerHoldsTheNode_EvictsIt_AndGenerates()
    {
        await using var holders = new IdleHolderHarness();
        var holder = await holders.AdmitIdleAsync();
        using var harness = Harness.Create(blockRuntime: false, gpuWorkGate: holders.Gate, idlePreemption: holders.Broker);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("after the idle worker"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);
        AssertEx.Equal(expected: 1, holder.EvictionCount, "The refusal evicted the idle worker once.");
        AssertEx.Equal(expected: 1, harness.Runtime.CallCount);
    }

    /// <summary>The gate refuses the job beside the vLLM server; its one retry waits an idle server out and refuses behind a serving one.</summary>
    [Test]
    [RunOn(OS.Linux)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RunJob_BesideTheVllmServer_YieldsAnIdleOne_AndRefusesBehindABusyOne(bool busy)
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync();
        var lease = await vllm.AcquireReadyAsync();
        if (!busy)
        {
            await lease.DisposeAsync();
        }

        using var harness = Harness.Create(blockRuntime: false, gpuWorkGate: vllm.Gate, idlePreemption: vllm.Broker);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("beside vllm"), CancellationToken.None);

        if (busy)
        {
            await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);
            await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.ChatModelBusy, GpuWorkHolderNotice.VllmBusyMessage);
            AssertEx.Equal(expected: 0, harness.Runtime.CallCount, "sd-server never loads beside a serving vLLM.");
            AssertEx.Empty(vllm.Supervisor.Stops);
            await lease.DisposeAsync();
            return;
        }

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);
        AssertEx.Equal("1", string.Join(',', vllm.Supervisor.Stops), "The idle server was stopped before the image loaded.");
        AssertEx.Equal(expected: 1, harness.Runtime.CallCount);
    }

    /// <summary>An admitted job paused before its runtime call holds the GPU against a cold vLLM start: the gate refuses the start, naming the job.</summary>
    [Test]
    [RunOn(OS.Linux)]
    public async Task AnAdmittedJob_PausedBeforeGenerating_RefusesAColdVllmStart()
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync();
        using var harness = Harness.Create(blockRuntime: false, gpuWorkGate: vllm.Gate, idlePreemption: vllm.Broker);
        harness.Store.MarkGeneratingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("before vllm"), CancellationToken.None);
        await harness.Store.MarkingGenerating.Task.WaitAsync(TestBudgets.Contended);

        var refused = await AssertEx.ThrowsAsync<VllmServerStartException>(() => vllm.Coordinator.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None));

        AssertEx.Contains(refused.Message, "an image generation");
        AssertEx.Empty(vllm.Supervisor.Starts, "No vLLM process was spawned beside the admitted image job.");
        harness.Store.MarkGeneratingGate.SetResult();
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);
        AssertEx.Equal(expected: 1, harness.Runtime.CallCount);
    }

    /// <summary>A cold vLLM start that took its gate hold but has not registered as a tenant yet still refuses the job: the conflict is the gate's, not the broker's.</summary>
    [Test]
    [RunOn(OS.Linux)]
    public async Task AColdVllmStart_PausedRightAfterItsGateHold_RefusesTheJob()
    {
        var broker = new GpuIdleHolderBroker();
        using var gate = new PausingVllmGate(new GpuWorkGate(broker));
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(gate, broker);
        using var harness = Harness.Create(blockRuntime: false, gpuWorkGate: gate, idlePreemption: broker);
        var acquiring = vllm.Coordinator.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);
        await gate.VllmHeld.Task.WaitAsync(TestBudgets.Contended);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("beside a cold start"), CancellationToken.None);
        await AssertEx.EventuallyAsync(() => harness.Store.StatusOf(jobId) is ImageJobStatus.Failed or ImageJobStatus.Succeeded, TestBudgets.Contended,
            $"Job {jobId} never finished.");

        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.ChatModelBusy, GpuWorkHolderNotice.VllmBusyMessage);
        AssertEx.Equal(expected: 0, harness.Runtime.CallCount, "sd-server never loads beside a starting vLLM server.");
        gate.Proceed.Set();
        await using var lease = await acquiring.WaitAsync(TestBudgets.Contended);
        AssertEx.Equal(VllmServerPhase.Ready, vllm.Coordinator.State.Phase);
    }

    /// <summary>A RUNNING experiment is never preempted: the job refuses at once with the holder-neutral message, and the demand waits for the job's end.</summary>
    [Test]
    public async Task RunJob_WhileAModelLabExperimentRuns_RefusesAtOnce_AndLatchesTheDemand()
    {
        await using var holders = new IdleHolderHarness();
        var holder = await holders.AdmitAsync();
        using var harness = Harness.Create(blockRuntime: false, gpuWorkGate: holders.Gate, idlePreemption: holders.Broker);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("during the experiment"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);
        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.TrainingRunning, ImageJobCoordinator.GpuBusyMessage);
        AssertEx.Equal(FakeGpuIdleHolder.HolderState.Active, holder.State, "An active experiment is never preempted.");
        AssertEx.True(holder.PreemptionPending, "The refused job's demand is served when the experiment ends.");
        AssertEx.Equal(expected: 0, harness.Runtime.CallCount);
    }

    [Test]
    public async Task RunJob_WithIdleLlamaServerResidents_EjectsEveryRoleGracefullyBeforeGenerating()
    {
        // An idle 27B chat model can hold the VRAM sd-server needs to load its weights inside the job.
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.ListRunningProcesses().Returns([Resident("chat-27b", ModelRole.Chat), Resident("embedder", ModelRole.Embedding)]);
        using var harness = Harness.Create(blockRuntime: false, llamaSupervisor: supervisor);
        var callsBeforeEject = new ConcurrentBag<int>();
        supervisor.EjectAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                  .Returns(_ =>
                  {
                      callsBeforeEject.Add(harness.Runtime.CallCount);
                      return LlamaServerEjectOutcome.Ejected;
                  });

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("free the vram"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);
        // Not an operator eject: freeing VRAM for an image must not stop background work from reloading the model.
        await supervisor.Received(1).EjectAsync("chat-27b", ModelRole.Chat, false, Arg.Any<CancellationToken>(), operatorRequested: false);
        await supervisor.Received(1).EjectAsync("embedder", ModelRole.Embedding, false, Arg.Any<CancellationToken>(), operatorRequested: false);
        AssertEx.Equal(expected: 2, callsBeforeEject.Count);
        AssertEx.True(callsBeforeEject.All(static calls => calls == 0), "Both residents must be ejected before the runtime is called.");
    }

    [Test]
    public async Task RunJob_WhileALlamaServerRequestIsInFlight_FailsWithTheBusyMessageAndEjectsNothing()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.ListRunningProcesses().Returns([Resident("chat-27b", ModelRole.Chat, activeLeases: 1), Resident("embedder", ModelRole.Embedding)]);
        using var harness = Harness.Create(blockRuntime: false, llamaSupervisor: supervisor);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("while chatting"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);
        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.ChatModelBusy,
            "A chat model is still generating; wait for it to finish, then retry the image.");
        AssertEx.Equal(expected: 0, harness.Runtime.CallCount, "The runtime must not be called while a chat request holds the GPU.");
        await supervisor.DidNotReceiveWithAnyArgs().EjectAsync(default!, default, default, default);
    }

    [Test]
    public async Task RunJob_WithNoLlamaServerResident_GeneratesWithoutEjecting()
    {
        var supervisor = NoLlamaServerResidents();
        using var harness = Harness.Create(blockRuntime: false, llamaSupervisor: supervisor);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("nothing resident"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);
        AssertEx.Equal(expected: 1, harness.Runtime.CallCount);
        await supervisor.DidNotReceiveWithAnyArgs().EjectAsync(default!, default, default, default);
    }

    [Test]
    public async Task RunJob_GpuOutOfMemory_FailsWithTheRuntimesInstruction()
    {
        const string instruction = "The GPU ran out of memory while loading the image model. Unload other models and retry.";
        using var harness = Harness.Create(blockRuntime: false, runtimeFailure: new StableDiffusionRuntimeException(instruction)
        {
            OutOfMemory = true
        });

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("oom"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);

        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.OutOfMemory, instruction);
    }

    [Test]
    public async Task RunJob_LoadedModelCapReached_FailsWithTheRuntimesInstruction()
    {
        const string instruction = "The maximum number of local image models are already loaded. Unload a model or raise the limit, then try again.";
        using var harness = Harness.Create(blockRuntime: false, runtimeFailure: new StableDiffusionRuntimeException(instruction)
        {
            LoadedModelCapReached = true
        });

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("cap"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);

        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.LoadedModelCapReached, instruction);
    }

    /// <summary>The runtime's "unloaded while starting" failure is its own reason with the runtime's retry text, not the generic one.</summary>
    [Test]
    public async Task RunJob_ModelUnloadedWhileStarting_FailsWithTheRuntimesRetryInstruction()
    {
        const string instruction = "The image runtime unloaded the model while the generation was starting. Try again.";
        using var harness = Harness.Create(blockRuntime: false, runtimeFailure: new StableDiffusionRuntimeException(instruction)
        {
            ModelUnloadedWhileStarting = true
        });

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("unloaded"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);

        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.ModelUnloadedWhileStarting, instruction);
    }

    [Test]
    public async Task RunJob_UnclassifiedRuntimeFailure_FailsWithTheGenericReasonAndNeverTheRawMessage()
    {
        using var harness = Harness.Create(blockRuntime: false,
            runtimeFailure: new StableDiffusionRuntimeException("The image runtime rejected the generation request."));

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("generic"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);

        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.Generic, "Image generation failed.");
    }

    [Test]
    public async Task EnqueueAsync_WhenAJobIsRunning_HoldsTheSecondQueued()
    {
        using var harness = Harness.Create(blockRuntime: true);

        var first = await harness.Coordinator.EnqueueAsync(NewInput("first"), CancellationToken.None);
        await harness.Runtime.Started.WaitAsync(Timeout);

        var second = await harness.Coordinator.EnqueueAsync(NewInput("second"), CancellationToken.None);

        // The single generation slot is held by the first (blocked) job, so the second job's detached run task is parked
        // on _generationSlot.WaitAsync and cannot reach the runtime or flip to Generating until the first releases. That
        // is a structural guarantee, not a timing one, so the second is observably still Queued with no wall-clock wait.
        var secondView = await harness.Coordinator.GetAsync(second, CancellationToken.None);
        AssertEx.Equal(ImageJobStatus.Queued, AssertEx.NotNull(secondView).Status);
        AssertEx.Equal(expected: 1, harness.Runtime.CallCount);

        var firstView = await harness.Coordinator.GetAsync(first, CancellationToken.None);
        AssertEx.Equal(ImageJobStatus.Generating, AssertEx.NotNull(firstView).Status);

        harness.Runtime.Release();
    }

    [Test]
    public async Task EnqueueAsync_WhenRuntimeMutationReserved_RejectsBeforePersistence()
    {
        using var harness = Harness.Create(blockRuntime: false, admitJobs: false);

        _ = await AssertEx.ThrowsAsync<ImageRuntimeBusyException>(() => harness.Coordinator.EnqueueAsync(NewInput("blocked-by-runtime-mutation"), CancellationToken.None));

        AssertEx.Empty((await harness.Coordinator.ListAsync(limit: 50, offset: 0, activeOnly: false, CancellationToken.None)).Items);
        AssertEx.Equal(expected: 0, harness.ActivityGate.ActiveLeaseCount);
        await harness.JobCreated.DidNotReceiveWithAnyArgs().PublishCreatedAsync(default, Guid.Empty, default);
    }

    [Test]
    public async Task CancelAsync_WhenQueued_NeverStartsTheRuntime()
    {
        using var harness = Harness.Create(blockRuntime: true);

        _ = await harness.Coordinator.EnqueueAsync(NewInput("running"), CancellationToken.None);
        await harness.Runtime.Started.WaitAsync(Timeout);

        var queued = await harness.Coordinator.EnqueueAsync(NewInput("queued-then-cancelled"), CancellationToken.None);
        var cancelled = await harness.Coordinator.CancelAsync(queued, CancellationToken.None);
        AssertEx.True(cancelled, "Cancelling a tracked queued job returns true.");

        await WaitForStatusAsync(harness, queued, ImageJobStatus.Cancelled);

        // The runtime was only ever entered by the running job — the cancelled-while-queued job never called it.
        AssertEx.Equal(expected: 1, harness.Runtime.CallCount);
        AssertEx.False(harness.Runtime.Prompts.Contains("queued-then-cancelled"), "A cancelled queued job must never reach the runtime.");

        harness.Runtime.Release();
    }

    [Test]
    public async Task CancelAsync_WhenGenerating_CancelsTheRuntimeToken()
    {
        using var harness = Harness.Create(blockRuntime: true);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("running-then-cancelled"), CancellationToken.None);
        await harness.Runtime.Started.WaitAsync(Timeout);

        var cancelled = await harness.Coordinator.CancelAsync(jobId, CancellationToken.None);
        AssertEx.True(cancelled, "Cancelling a tracked generating job returns true.");

        // The runtime was blocked awaiting the ct; cancellation unblocks it and the job lands Cancelled.
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Cancelled);
        AssertEx.True(harness.Runtime.ObservedCancellation, "The runtime's cancellation token must have been signalled.");
    }

    [Test]
    public async Task GenerateAsync_WhenCompleted_PersistsImageThenMarksSucceeded()
    {
        using var harness = Harness.Create(blockRuntime: false);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("completes"), CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);

        var view = AssertEx.NotNull(await harness.Coordinator.GetAsync(jobId, CancellationToken.None));
        var imageId = AssertEx.NotNull((object?)view.ImageId, "A succeeded job records the produced image id.");
        // The image was persisted through the blob store, and its id matches the one stamped on the job.
        AssertEx.True(harness.Images.Added.TryGetValue((Guid)imageId, out var storedJobId), "The image must be persisted via the store.");
        AssertEx.Equal(jobId, storedJobId);
        AssertEx.NotNull((object?)view.DurationMs, "A succeeded job records its duration.");
        AssertEx.Equal(expected: 0, harness.ActivityGate.ActiveLeaseCount);
    }

    /// <summary>
    ///     The runtime rounds the requested size up (a requested 100x512 is produced as 128x512). The succeeded
    ///     job must record the dimensions the runtime reported producing, not the ones that were requested — otherwise
    ///     the job card describes an image that does not exist.
    /// </summary>
    [Test]
    public async Task GenerateAsync_WhenTheRuntimeRoundedTheSize_RecordsTheProducedDimensionsOnTheJob()
    {
        using var harness = Harness.Create(blockRuntime: false, producedSize: (128, 512));

        var input = NewInput("rounded-up") with
        {
            Width = 100,
            Height = 512
        };
        var jobId = await harness.Coordinator.EnqueueAsync(input, CancellationToken.None);

        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);

        var view = AssertEx.NotNull(await harness.Coordinator.GetAsync(jobId, CancellationToken.None));
        AssertEx.Equal(expected: 128, view.Width, "A succeeded job must report the produced width (128), not the requested one (100).");
        AssertEx.Equal(expected: 512, view.Height);
    }

    [Test]
    public async Task RunJob_RuntimeReportsItsOwnQueueAfterLoading_NeverRewindsTheJobToQueued()
    {
        // On a cold spawn the daemon reports its own queue after Loading; a job that already holds the generation slot
        // must not rewind to Queued. Once Generating, a job only moves forward.
        using var harness = Harness.Create(blockRuntime: false,
            reportedPhases: [ImageGenPhase.Loading, ImageGenPhase.Queued, ImageGenPhase.Encoding, ImageGenPhase.Sampling]);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("cold spawn"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);

        var phases = harness.Coordinator.SnapshotBufferedEvents(jobId).Select(static item => item.Phase).ToList();
        var firstGenerating = phases.IndexOf(ImageJobStatus.Generating.ToString());
        AssertEx.True(firstGenerating > 0, "The job must have been published Generating.");
        AssertEx.False(phases.Skip(firstGenerating).Contains(ImageJobStatus.Queued.ToString()), $"The job was rewound to Queued: {string.Join(", ", phases)}");
    }

    [Test]
    public async Task RunJob_ImageServerDiedUnderTheJob_FailsWithTheRuntimesExplanation()
    {
        const string explanation = "The image server stopped unexpectedly (exit code 137). It restarts with the next generation.";
        using var harness = Harness.Create(blockRuntime: false, runtimeFailure: new StableDiffusionRuntimeException(explanation)
        {
            ProcessExited = true
        });

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("daemon dies"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Failed);

        await AssertFailedWithAsync(harness, jobId, ImageJobFailureReason.ProcessExited, explanation);
    }

    [Test]
    public async Task DeleteAsync_WhenTerminal_RemovesTheRowsAndAsksForTheBlobsAndDropsTheReplayLog()
    {
        using var harness = Harness.Create(blockRuntime: false);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("deleted-after-it-finished"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);

        var outcome = await harness.Coordinator.DeleteAsync(jobId, CancellationToken.None);

        AssertEx.Equal(ImageJobDeleteOutcome.Deleted, outcome);
        _ = await AssertEx.ThrowsAsync<ImageNotFoundException>(() => harness.Coordinator.GetAsync(jobId, CancellationToken.None),
            "The deleted job must no longer resolve.");
        AssertEx.True(harness.Images.BlobRemovals.ContainsKey(jobId), "The blobs the delete unreferenced must be handed to the image store.");
        // A late hub subscriber must replay nothing for a job that no longer exists — the terminal event would
        // otherwise linger in the replay log for the whole retention window.
        AssertEx.Empty(harness.Coordinator.SnapshotBufferedEvents(jobId));
    }

    /// <summary>
    ///     The refusal, mirroring the benchmark project delete: a job the node is still working on is not deleted and
    ///     not cancelled on the operator's behalf — and nothing is removed, so the refusal is never half-applied.
    /// </summary>
    [Test]
    public async Task DeleteAsync_WhileGenerating_IsRefusedAndRemovesNothing()
    {
        using var harness = Harness.Create(blockRuntime: true);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("still-running"), CancellationToken.None);
        await harness.Runtime.Started.WaitAsync(Timeout);

        var outcome = await harness.Coordinator.DeleteAsync(jobId, CancellationToken.None);

        AssertEx.Equal(ImageJobDeleteOutcome.NotTerminal, outcome);
        AssertEx.NotNull(await harness.Coordinator.GetAsync(jobId, CancellationToken.None), "A refused delete must leave the job row in place.");
        AssertEx.Empty(harness.Images.BlobRemovals, "A refused delete must not touch any blob.");

        harness.Runtime.Release();
    }

    [Test]
    public async Task DeleteAsync_WhileQueuedBehindARunningJob_IsRefused()
    {
        using var harness = Harness.Create(blockRuntime: true);

        _ = await harness.Coordinator.EnqueueAsync(NewInput("holds-the-slot"), CancellationToken.None);
        await harness.Runtime.Started.WaitAsync(Timeout);
        var queued = await harness.Coordinator.EnqueueAsync(NewInput("waiting-for-the-slot"), CancellationToken.None);

        AssertEx.Equal(ImageJobDeleteOutcome.NotTerminal, await harness.Coordinator.DeleteAsync(queued, CancellationToken.None));

        harness.Runtime.Release();
    }

    [Test]
    public async Task DeleteAsync_WhenJobUnknown_ThrowsImageNotFound()
    {
        using var harness = Harness.Create(blockRuntime: false);

        _ = await AssertEx.ThrowsAsync<ImageNotFoundException>(() => harness.Coordinator.DeleteAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task CancelAsync_WhenTheJobAlreadyFinished_ReturnsFalseRatherThanNotFound()
    {
        using var harness = Harness.Create(blockRuntime: false);
        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("cancelled-after-it-finished"), CancellationToken.None);
        await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);

        // A known job past its terminal door is the endpoint's 409, kept apart from the unknown id's 404 (which throws).
        // The run task drops its token just after the terminal write, so the answer settles to false rather than being false at once.
        await AssertEx.EventuallyAsync(async () => !await harness.Coordinator.CancelAsync(jobId, CancellationToken.None), Timeout,
            "Cancelling a finished job must answer false.");
    }

    [Test]
    public async Task CancelAndGet_WhenJobUnknown_ThrowImageNotFound()
    {
        using var harness = Harness.Create(blockRuntime: false);

        _ = await AssertEx.ThrowsAsync<ImageNotFoundException>(() => harness.Coordinator.CancelAsync(Guid.NewGuid(), CancellationToken.None));
        _ = await AssertEx.ThrowsAsync<ImageNotFoundException>(() => harness.Coordinator.GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    /// <summary>
    ///     The page is a window on the newest-first order, and <c>TotalCount</c> describes the whole table rather than
    ///     the window — without that a client could bound its reads but never number them.
    /// </summary>
    [Test]
    public async Task ListAsync_PagesNewestFirstAndReportsTheUnpagedTotal()
    {
        using var harness = Harness.Create(blockRuntime: false);

        var ids = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            var jobId = await harness.Coordinator.EnqueueAsync(NewInput($"paged-{index}"), CancellationToken.None);
            await WaitForStatusAsync(harness, jobId, ImageJobStatus.Succeeded);
            ids.Add(jobId);
        }

        var firstPage = await harness.Coordinator.ListAsync(limit: 2, offset: 0, activeOnly: false, CancellationToken.None);
        AssertEx.Equal(expected: 2, firstPage.Items.Count);
        AssertEx.Equal(expected: 3, firstPage.TotalCount, "TotalCount counts every job, not the page.");

        var secondPage = await harness.Coordinator.ListAsync(limit: 2, offset: 2, activeOnly: false, CancellationToken.None);
        AssertEx.Equal(expected: 1, secondPage.Items.Count);
        AssertEx.Equal(expected: 3, secondPage.TotalCount);

        // The two pages together are the whole table with no row seen twice, which is what a stable order buys.
        var paged = firstPage.Items.Concat(secondPage.Items).Select(view => view.Id).ToArray();
        AssertEx.Equal(expected: 3, paged.Distinct().Count(), "No job may appear on two pages.");
        AssertEx.True(ids.TrueForAll(paged.Contains), "Every job must appear on exactly one page.");
    }

    [Test]
    public async Task DisposeAsync_WhenAJobIsGenerating_PersistsCancelledBeforeReturning()
    {
        using var harness = Harness.Create(blockRuntime: true);

        var jobId = await harness.Coordinator.EnqueueAsync(NewInput("interrupted-by-shutdown"), CancellationToken.None);
        await harness.Runtime.Started.WaitAsync(Timeout);

        // Graceful shutdown: DisposeAsync cancels the in-flight job and drains its run task, so the terminal Cancelled
        // state is persisted BEFORE DisposeAsync returns (no reliance on the startup reconciler for a clean shutdown).
        await harness.Coordinator.DisposeAsync();

        AssertEx.Equal(ImageJobStatus.Cancelled, harness.Store.StatusOf(jobId));
        AssertEx.True(harness.Runtime.ObservedCancellation, "The runtime's cancellation token must have been signalled.");
    }

    [Test]
    public async Task EvictionTimer_WhenTerminalLogPassesRetentionOnAnIdleNode_EvictsWithoutANewEnqueue()
    {
        // The periodic eviction timer must release a terminal job's replay log after the retention window even when no
        // further job ever starts (before the timer existed, EnqueueAsync was the only eviction trigger, so the last
        // jobs' logs lingered on an idle node indefinitely).
        var timeProvider = new TimerCapturingTimeProvider();
        var runtime = new FakeImageRuntime(blockUntilReleased: false);
        var store = new FakeImageJobStore();

        var services = new ServiceCollection();
        services.AddScoped<IImageJobStore>(_ => store);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        using var coordinator = new ImageJobCoordinator(runtime,
            new FakeGeneratedImageStore(),
            scopeFactory,
            new NullImageJobEventPublisher(),
            timeProvider,
            NullLogger<ImageJobCoordinator>.Instance,
            new FakeImageRuntimeActivityGate(),
            new GpuWorkGate(),
            NoOpGpuIdleHolderPreemption.Instance,
            NoLlamaServerResidents(),
            InstalledModels(),
            new NullJobCreatedPublisher());
        AssertEx.NotNull(timeProvider.EvictionCallback, "The coordinator must arm a periodic eviction timer at construction.");

        var jobId = await coordinator.EnqueueAsync(NewInput("idle-eviction"), CancellationToken.None);
        await AssertEx.EventuallyAsync(() => store.StatusOf(jobId) == ImageJobStatus.Succeeded, Timeout,
            $"Job {jobId} did not reach status {ImageJobStatus.Succeeded}.");
        AssertEx.NotEmpty(coordinator.SnapshotBufferedEvents(jobId));

        // Before the retention window elapses a timer tick must keep the log (late subscribers can still replay it).
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        timeProvider.FireEvictionTick();
        AssertEx.NotEmpty(coordinator.SnapshotBufferedEvents(jobId));

        // Past retention, the SAME idle-node tick path evicts it — no Enqueue involved. The terminal mark is stamped by
        // the run task, so tolerate the tiny window between the persisted status and the buffered terminal event.
        timeProvider.Advance(TimeSpan.FromMinutes(10));
        await AssertEx.EventuallyAsync(() =>
        {
            timeProvider.FireEvictionTick();
            return coordinator.SnapshotBufferedEvents(jobId).Count == 0;
        }, Timeout, "The idle eviction tick must release the terminal job's replay log after retention.");
    }

    // Minimal TimeProvider for the eviction test: settable clock + captures the coordinator's periodic timer callback
    // so a test can fire ticks deterministically (the returned timer itself never fires on its own).
    private sealed class TimerCapturingTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = DateTimeOffset.UtcNow;
        private object? _evictionState;

        public TimerCallback? EvictionCallback { get; private set; }

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }

        public void Advance(TimeSpan by)
        {
            _utcNow += by;
        }

        public void FireEvictionTick()
        {
            EvictionCallback?.Invoke(_evictionState);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            EvictionCallback = callback;
            _evictionState = state;
            return new InertTimer();
        }

        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                return true;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync()
            {
                return ValueTask.CompletedTask;
            }
        }
    }

    [Test]
    public async Task ImageJobHub_WhenLateSubscriber_ReplaysBufferedEventsInSeqOrder()
    {
        var jobId = Guid.NewGuid();
        var event0 = new ImageJobStatusEvent
        {
            JobId = jobId,
            Phase = ImageJobStatus.Queued.ToString(),
            QueuePosition = null,
            ElapsedMs = null,
            ImageId = null,
            SanitizedError = null,
            OccurredAtUtc = 1,
            Seq = 0
        };
        var event1 = new ImageJobStatusEvent
        {
            JobId = jobId,
            Phase = ImageJobStatus.Generating.ToString(),
            QueuePosition = null,
            ElapsedMs = 0,
            ImageId = null,
            SanitizedError = null,
            OccurredAtUtc = 2,
            Seq = 1
        };

        var coordinator = Substitute.For<IImageJobCoordinator>();
        coordinator.SnapshotBufferedEvents(jobId).Returns([event0, event1]);

        var groups = Substitute.For<IGroupManager>();
        var clients = Substitute.For<IHubCallerClients>();
        var caller = Substitute.For<ISingleClientProxy>();
        clients.Caller.Returns(caller);
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-1");

        using var hub = new ImageJobHub(coordinator)
        {
            Groups = groups,
            Clients = clients,
            Context = context
        };

        await hub.Subscribe(jobId);

        // Join-then-replay: the connection is added to the per-job group first, then every buffered event is replayed to
        // the caller in seq order.
        await groups.Received(1).AddToGroupAsync("conn-1", ImageJobHub.JobGroup(jobId), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            caller.SendCoreAsync(ImageJobHubEvents.StatusChanged, Arg.Is<object?[]>(args => args.Length == 1 && ((ImageJobStatusHubMessage)args[0]!).Seq == 0), Arg.Any<CancellationToken>());
            caller.SendCoreAsync(ImageJobHubEvents.StatusChanged, Arg.Is<object?[]>(args => args.Length == 1 && ((ImageJobStatusHubMessage)args[0]!).Seq == 1), Arg.Any<CancellationToken>());
        });
    }

    private static ILlamaServerProcessSupervisor NoLlamaServerResidents()
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        supervisor.ListRunningProcesses().Returns([]);
        return supervisor;
    }

    private static LlamaServerRunningProcess Resident(string modelName, ModelRole role, int activeLeases = 0)
    {
        return new LlamaServerRunningProcess
        {
            ModelName = modelName,
            Role = role,
            LastUsedUtc = DateTimeOffset.UnixEpoch,
            ActiveLeases = activeLeases
        };
    }

    /// <summary>A registry that reports every requested model as an installed SD1.5 set, so enqueue admits it.</summary>
    private static IImageModelRegistry InstalledModels()
    {
        var registry = Substitute.For<IImageModelRegistry>();
        registry.FindAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => new ImageModelRegistryEntry
                {
                    ModelName = call.Arg<string>(),
                    RepoId = "leejet/stable-diffusion-1.5-gguf",
                    Family = ImageModelFamily.Sd15,
                    Kind = ImageModelKind.Txt2Img,
                    Parts = [],
                    SizeBytes = 0,
                    SourceRevision = "main",
                    DownloadedAtUtc = DateTimeOffset.UnixEpoch
                });
        return registry;
    }

    private static CreateImageJobInput NewInput(string prompt)
    {
        return new CreateImageJobInput
        {
            ModelName = "leejet/stable-diffusion-1.5-gguf",
            Prompt = prompt,
            Seed = -1,
            Width = 512,
            Height = 512,
            Steps = 20,
            Sampler = "euler_a",
            CfgScale = 7.0
        };
    }

    // The stored row and the terminal push both carry the reason the UI translates, beside the English fallback text.
    private static async Task AssertFailedWithAsync(Harness harness, Guid jobId, ImageJobFailureReason reason, string sanitizedError)
    {
        var view = AssertEx.NotNull(await harness.Coordinator.GetAsync(jobId, CancellationToken.None));
        AssertEx.Equal(reason, view.FailureReason);
        AssertEx.Equal(sanitizedError, view.SanitizedError);
        await AssertEx.EventuallyAsync(() => harness.Coordinator.SnapshotBufferedEvents(jobId)
                                                    .Any(e => e.Phase == nameof(ImageJobStatus.Failed) && e.FailureReason == reason && e.SanitizedError == sanitizedError),
            Timeout,
            $"Job {jobId} pushed no Failed event carrying {reason}.");
    }

    private static async Task WaitForStatusAsync(Harness harness, Guid jobId, ImageJobStatus status)
    {
        await AssertEx.EventuallyAsync(() => harness.Store.StatusOf(jobId) == status, Timeout,
            $"Job {jobId} did not reach status {status}.");
    }

    private sealed record Harness : IDisposable
    {
        public required ImageJobCoordinator Coordinator { get; init; }

        public required FakeImageRuntime Runtime { get; init; }

        public required FakeImageJobStore Store { get; init; }

        public required FakeGeneratedImageStore Images { get; init; }

        public required FakeImageRuntimeActivityGate ActivityGate { get; init; }

        public required IJobCreatedPublisher JobCreated { get; init; }

        public void Dispose()
        {
            Coordinator.Dispose();
        }

        public static Harness Create(bool blockRuntime,
            bool admitJobs = true,
            (int Width, int Height)? producedSize = null,
            IGpuWorkGate? gpuWorkGate = null,
            ImageGenPhase[]? reportedPhases = null,
            Exception? runtimeFailure = null,
            ILlamaServerProcessSupervisor? llamaSupervisor = null,
            IGpuIdleHolderPreemption? idlePreemption = null)
        {
            var runtime = new FakeImageRuntime(blockRuntime, producedSize, reportedPhases, runtimeFailure);
            var store = new FakeImageJobStore();
            var images = new FakeGeneratedImageStore();
            var activityGate = new FakeImageRuntimeActivityGate(admitJobs);
            var jobCreated = Substitute.For<IJobCreatedPublisher>();

            var services = new ServiceCollection();
            services.AddScoped<IImageJobStore>(_ => store);
            var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

            // Ownership transfers to the returned Harness, whose Dispose disposes the coordinator (the using in each test).
#pragma warning disable CA2000 // Ownership transfers to the returned Harness.
            var coordinator = new ImageJobCoordinator(runtime,
                images,
                scopeFactory,
                new NullImageJobEventPublisher(),
                TimeProvider.System,
                NullLogger<ImageJobCoordinator>.Instance,
                activityGate,
                gpuWorkGate ?? new GpuWorkGate(),
                idlePreemption ?? NoOpGpuIdleHolderPreemption.Instance,
                llamaSupervisor ?? NoLlamaServerResidents(),
                InstalledModels(),
                jobCreated);
#pragma warning restore CA2000

            return new Harness
            {
                Coordinator = coordinator,
                Runtime = runtime,
                Store = store,
                Images = images,
                ActivityGate = activityGate,
                JobCreated = jobCreated
            };
        }
    }

    private sealed class FakeImageRuntimeActivityGate : IImageRuntimeActivityGate
    {
        private readonly bool _admitJobs;
        private int _activeLeaseCount;

        public FakeImageRuntimeActivityGate(bool admitJobs = true)
        {
            _admitJobs = admitJobs;
        }

        public int ActiveLeaseCount => Volatile.Read(ref _activeLeaseCount);

        public RuntimeActivitySnapshot GetSnapshot()
        {
            return new RuntimeActivitySnapshot
            {
                ActiveJobCount = ActiveLeaseCount,
                SpawnReadinessCount = 0,
                ResidentProcessCount = 0,
                MutationReserved = !_admitJobs,
                EvictionReserved = false
            };
        }

        public bool TryAcquireJobLease([NotNullWhen(true)] out IRuntimeActivityLease? lease)
        {
            if (!_admitJobs)
            {
                lease = null;
                return false;
            }

            _ = Interlocked.Increment(ref _activeLeaseCount);
            lease = new Lease(this);
            return true;
        }

        public bool TryAcquireSpawnReadinessLease([NotNullWhen(true)] out IRuntimeActivityLease? lease)
        {
            throw new NotSupportedException();
        }

        public bool TryAcquireResidentProcessLease([NotNullWhen(true)] out IRuntimeActivityLease? lease)
        {
            throw new NotSupportedException();
        }

        public bool TryAcquireEvictionReservation([NotNullWhen(true)] out IRuntimeActivityLease? lease)
        {
            throw new NotSupportedException();
        }

        public bool TryAcquireMutationReservation([NotNullWhen(true)] out IRuntimeActivityLease? lease)
        {
            throw new NotSupportedException();
        }

        private sealed class Lease : IRuntimeActivityLease
        {
            private readonly FakeImageRuntimeActivityGate _owner;
            private int _disposed;

            public Lease(FakeImageRuntimeActivityGate owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, value: 1) == 0)
                {
                    _ = Interlocked.Decrement(ref _owner._activeLeaseCount);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    // producedSize models a runtime that returns an image whose size differs from the request (stable-diffusion.cpp
    // rounds up to a multiple of 64); null echoes the request, the pre-existing behavior.
    private sealed class FakeImageRuntime : IImageRuntime
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _blockUntilReleased;
        private readonly (int Width, int Height)? _producedSize;
        private readonly ImageGenPhase[] _reportedPhases;
        private readonly Exception? _failure;
        private int _callCount;

        public FakeImageRuntime(bool blockUntilReleased,
            (int Width, int Height)? producedSize = null,
            ImageGenPhase[]? reportedPhases = null,
            Exception? failure = null)
        {
            _blockUntilReleased = blockUntilReleased;
            _producedSize = producedSize;
            _reportedPhases = reportedPhases ?? [ImageGenPhase.Generating];
            _failure = failure;
        }

        public int CallCount => Volatile.Read(ref _callCount);
        public bool ObservedCancellation { get; private set; }
        public ConcurrentBag<string> Prompts { get; } = [];

        public Task Started => _started.Task;

        public void Release()
        {
            _ = _release.TrySetResult();
        }

        public async Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, IProgress<ImageGenProgress> progress, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _callCount);
            Prompts.Add(request.Prompt);
            _ = _started.TrySetResult();

            foreach (var phase in _reportedPhases)
            {
                progress.Report(new ImageGenProgress
                {
                    Phase = phase,
                    Elapsed = TimeSpan.Zero
                });
            }

            if (_failure is not null)
            {
                throw _failure;
            }

            try
            {
                if (_blockUntilReleased)
                {
                    await _release.Task.WaitAsync(ct);
                }

                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                ObservedCancellation = true;
                throw;
            }

            return new ImageGenerationResult
            {
                ImageBytes = new byte[]
                {
                    1,
                    2,
                    3,
                    4
                },
                Width = _producedSize?.Width ?? request.Width,
                Height = _producedSize?.Height ?? request.Height,
                Seed = 42,
                Duration = TimeSpan.FromMilliseconds(7)
            };
        }
    }

    /// <summary>The real gate, holding a vLLM start right after its shared hold is taken: the window before the tenant registers.</summary>
    private sealed class PausingVllmGate : IGpuWorkGate, IDisposable
    {
        private readonly IGpuWorkGate _inner;

        public PausingVllmGate(IGpuWorkGate inner)
        {
            _inner = inner;
        }

        public TaskCompletionSource VllmHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Proceed { get; } = new();

        public GpuWorkKind? ExclusiveKind => _inner.ExclusiveKind;

        public IReadOnlyList<GpuWorkKind> Holders => _inner.Holders;

        public bool TryBeginExclusive(GpuWorkKind kind, [NotNullWhen(true)] out IDisposable? handle) =>
            _inner.TryBeginExclusive(kind, out handle);

        public bool TryBeginShared(GpuWorkKind kind, [NotNullWhen(true)] out IDisposable? handle)
        {
            if (!_inner.TryBeginShared(kind, out handle))
            {
                return false;
            }

            if (kind == GpuWorkKind.VllmServer)
            {
                // On the start's own thread-pool thread: the coordinator is blocked between its hold and its tenant registration.
                VllmHeld.TrySetResult();
                AssertEx.True(Proceed.Wait(TestBudgets.Contended), "The test never released the paused vLLM start.");
            }

            return true;
        }

        public void Dispose() =>
            Proceed.Dispose();
    }

    private sealed class FakeImageJobStore : IImageJobStore
    {
        private readonly ConcurrentDictionary<Guid, ImageJobView> _jobs = new();
        private readonly Lock _updateLock = new();

        public ImageJobStatus? StatusOf(Guid jobId)
        {
            return _jobs.TryGetValue(jobId, out var view) ? view.Status : null;
        }

        public Task CreateQueuedAsync(ImageJobCreate create, CancellationToken cancellationToken)
        {
            _jobs[create.Id] = new ImageJobView
            {
                Id = create.Id,
                ModelName = create.ModelName,
                Prompt = create.Prompt,
                NegativePrompt = create.NegativePrompt,
                Seed = create.Seed,
                Width = create.Width,
                Height = create.Height,
                Steps = create.Steps,
                Sampler = create.Sampler,
                CfgScale = create.CfgScale,
                Status = ImageJobStatus.Queued,
                CreatedAtUtc = create.CreatedAtUtc
            };
            return Task.CompletedTask;
        }

        public Task<ImageJobView?> GetAsync(Guid jobId, CancellationToken cancellationToken)
        {
            return Task.FromResult(_jobs.TryGetValue(jobId, out var view) ? view : null);
        }

        public Task<IReadOnlyList<ImageJobView>> ListAsync(int limit, int offset, bool activeOnly, CancellationToken cancellationToken)
        {
            var page = _jobs.Values
                            .Where(view => !activeOnly || view.Status is ImageJobStatus.Queued or ImageJobStatus.Generating)
                            .OrderByDescending(view => view.CreatedAtUtc)
                            .ThenByDescending(view => view.Id)
                            .Skip(Math.Max(val1: 0, offset))
                            .Take(Math.Max(val1: 0, limit))
                            .ToArray();
            return Task.FromResult<IReadOnlyList<ImageJobView>>(page);
        }

        public Task<int> CountAsync(bool activeOnly, CancellationToken cancellationToken)
        {
            return Task.FromResult(_jobs.Values.Count(view => !activeOnly || view.Status is ImageJobStatus.Queued or ImageJobStatus.Generating));
        }

        public Task<IReadOnlyList<string>?> DeleteAsync(Guid jobId, CancellationToken cancellationToken)
        {
            if (!_jobs.TryRemove(jobId, out var view))
            {
                return Task.FromResult<IReadOnlyList<string>?>(result: null);
            }

            // One recorded blob path per produced image, matching the real store's contract (no image → no path).
            IReadOnlyList<string> paths = view.ImageId is { } imageId ? [imageId.ToString("D")] : [];
            return Task.FromResult<IReadOnlyList<string>?>(paths);
        }

        /// <summary>When set, the generating write waits for it: the job is admitted and paused before its runtime call.</summary>
        public TaskCompletionSource? MarkGeneratingGate { get; set; }

        /// <summary>Completes once a generating write has begun.</summary>
        public TaskCompletionSource MarkingGenerating { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task MarkGeneratingAsync(Guid jobId, long startedAtUtc, CancellationToken cancellationToken)
        {
            MarkingGenerating.TrySetResult();
            if (MarkGeneratingGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            Update(jobId, view => view with
            {
                Status = ImageJobStatus.Generating,
                StartedAtUtc = startedAtUtc
            });
        }

        public Task MarkSucceededAsync(Guid jobId,
            Guid imageId,
            long completedAtUtc,
            long durationMs,
            int outputWidth,
            int outputHeight,
            long resolvedSeed,
            CancellationToken cancellationToken)
        {
            Update(jobId, view => view with
            {
                Status = ImageJobStatus.Succeeded,
                ImageId = imageId,
                CompletedAtUtc = completedAtUtc,
                DurationMs = durationMs,
                Width = outputWidth > 0 ? outputWidth : view.Width,
                Height = outputHeight > 0 ? outputHeight : view.Height,
                Seed = resolvedSeed >= 0 ? resolvedSeed : view.Seed
            });
            return Task.CompletedTask;
        }

        public Task MarkFailedAsync(Guid jobId, ImageJobFailureReason reason, string sanitizedError, long completedAtUtc, CancellationToken cancellationToken)
        {
            Update(jobId, view => view with
            {
                Status = ImageJobStatus.Failed,
                FailureReason = reason,
                SanitizedError = sanitizedError,
                CompletedAtUtc = completedAtUtc
            });
            return Task.CompletedTask;
        }

        public Task MarkCancelledAsync(Guid jobId, long completedAtUtc, CancellationToken cancellationToken)
        {
            Update(jobId, view => view with
            {
                Status = ImageJobStatus.Cancelled,
                CompletedAtUtc = completedAtUtc
            });
            return Task.CompletedTask;
        }

        public Task MarkCancellationRequestedAsync(Guid jobId, long requestedAtUtc, CancellationToken cancellationToken)
        {
            Update(jobId, view => view with
            {
                CancellationRequestedAtUtc = requestedAtUtc
            });
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Guid>> MarkInterruptedFailedAsync(string sanitizedError, long completedAtUtc, CancellationToken cancellationToken)
        {
            var interrupted = _jobs.Values
                                   .Where(view => view.Status is ImageJobStatus.Queued or ImageJobStatus.Generating)
                                   .Select(view => view.Id)
                                   .ToArray();
            foreach (var jobId in interrupted)
            {
                Update(jobId, view => view with
                {
                    Status = ImageJobStatus.Failed,
                    FailureReason = ImageJobFailureReason.Interrupted,
                    SanitizedError = sanitizedError,
                    CompletedAtUtc = completedAtUtc
                });
            }

            return Task.FromResult<IReadOnlyList<Guid>>(interrupted);
        }

        // Serialized read-modify-write: the run task's terminal mark and CancelAsync's cancellation-requested mark race
        // on the same row, and an unlocked check-then-set lets the later writer clobber the earlier one's status (the
        // real EF store is immune because SaveChanges only writes each call's changed columns).
        private void Update(Guid jobId, Func<ImageJobView, ImageJobView> mutate)
        {
            lock (_updateLock)
            {
                if (_jobs.TryGetValue(jobId, out var view))
                {
                    _jobs[jobId] = mutate(view);
                }
            }
        }
    }

    private sealed class FakeGeneratedImageStore : IGeneratedImageStore
    {
        public ConcurrentDictionary<Guid, Guid> Added { get; } = new();

        /// <summary>Job ids whose blobs were asked to be removed, with the paths handed over.</summary>
        public ConcurrentDictionary<Guid, IReadOnlyList<string>> BlobRemovals { get; } = new();

        public Task<GeneratedImageInfo> AddAsync(Guid jobId, Guid imageId, ReadOnlyMemory<byte> pngBytes, GeneratedImageMetadata metadata, CancellationToken cancellationToken)
        {
            Added[imageId] = jobId;
            return Task.FromResult(new GeneratedImageInfo
            {
                ImageId = imageId,
                JobId = jobId,
                MimeType = metadata.MimeType,
                Width = metadata.Width,
                Height = metadata.Height,
                SizeBytes = pngBytes.Length,
                CreatedAtUtc = 0
            });
        }

        public Task<GeneratedImageInfo> AddUploadAsync(ReadOnlyMemory<byte> bytes, GeneratedImageMetadata metadata, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<GeneratedImageContent?> OpenReadAsync(Guid imageId, CancellationToken cancellationToken)
        {
            return Task.FromResult<GeneratedImageContent?>(null);
        }

        public void RemoveJobBlobs(Guid jobId, IReadOnlyList<string> storagePaths)
        {
            BlobRemovals[jobId] = storagePaths;
        }

        public void RemoveUploadBlob(Guid imageId, string storagePath)
        {
            throw new NotSupportedException();
        }
    }
}
