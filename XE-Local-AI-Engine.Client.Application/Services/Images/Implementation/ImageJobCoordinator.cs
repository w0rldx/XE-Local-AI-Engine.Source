namespace XE_Local_AI_Engine.Client.Services.Images.Implementation;

using System.Collections.Concurrent;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Common;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp.Contracts;

/// <summary>
///     Default <see cref="IImageJobCoordinator" />, modeled on the GGUF download coordinator: a per-job in-flight
///     <see cref="CancellationTokenSource" /> registry, throttled progress push, detached run tasks, and generation
///     serialized through a single-slot <see cref="SemaphoreSlim" />.
/// </summary>
/// <remarks>
///     At most one job reaches the runtime at a time; extra jobs wait holding <see cref="ImageJobStatus.Queued" />,
///     never submitted until the slot frees, which bounds a kill+restart cancel to one job. Singleton: the registry
///     outlives the request, and the image is persisted encrypted-at-rest BEFORE the job is marked succeeded.
///     Progress carries coarse status plus the generation timeline (phase, steps, estimate), never the prompt or a
///     path. See docs/wiki/14-image-generation.md ("The job coordinator (serialized, singleton)").
/// </remarks>
public sealed class ImageJobCoordinator : IImageJobCoordinator, IDisposable, IAsyncDisposable
{
    private const int MaxEchoedModelNameLength = 120;

    // Any exclusive holder refuses an image: a training run, an evaluation, an export or a Model Lab experiment.
    internal const string GpuBusyMessage = "Other GPU work is using the GPU. Try again once it finishes.";

    // Minimum gap between two pushed step updates for one job, protecting the socket from a fast GPU sampling several steps per second. Milestones — the initial
    // push, every terminal push and every generation-phase transition — bypass it and are never delayed or dropped; only the step counter within a phase is limited.
    private static readonly TimeSpan ProgressPushInterval = TimeSpan.FromSeconds(1);

    // How long DisposeAsync waits for cancelled run tasks to persist their terminal state before letting go. Anything
    // that outlives the drain is terminalized by ImageJobStartupReconciler on the next boot.
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(3);

    // Per-job replay buffer cap and how long a terminal job's log lingers for a late subscriber. Only MILESTONES are buffered: at a couple of pushes a second a
    // minute-long job would evict its own opening events off a 128-entry log, replaying stale step counters and no phase transitions. Step updates go out live only.
    private const int MaxBufferedEventsPerJob = 128;
    private static readonly TimeSpan ReplayRetention = TimeSpan.FromMinutes(5);

    private readonly IImageRuntime _runtime;
    private readonly IGeneratedImageStore _imageStore;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IImageJobEventPublisher _eventPublisher;
    private readonly IJobCreatedPublisher _jobCreated;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ImageJobCoordinator> _logger;
    private readonly IImageRuntimeActivityGate _runtimeActivityGate;
    private readonly IGpuWorkGate _gpuWorkGate;
    private readonly IGpuIdleHolderPreemption _idlePreemption;
    private readonly ILlamaServerProcessSupervisor _llamaSupervisor;
    private readonly IImageModelRegistry _modelRegistry;

    private const string SourceImageMissing = "The source image no longer exists.";
    private const string EditModeUnsupportedByRuntime = "The image runtime build does not support this edit mode.";

    // Serializes generation to one running job; extra jobs wait here (still Queued) until the slot frees.
    private readonly SemaphoreSlim _generationSlot = new(initialCount: 1, maxCount: 1);

    // Keyed by job id. An in-flight job owns a live CTS; Cancel signals it via the registry.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _inFlight = new();
    private readonly ConcurrentDictionary<Guid, IRuntimeActivityLease> _runtimeActivityLeases = new();

    // Detached run tasks by job id so DisposeAsync can drain them (bounded) after cancelling — giving each run task a
    // chance to persist its terminal state before the process exits.
    private readonly ConcurrentDictionary<Guid, Task> _runTasks = new();

    // Last instant a throttled progress push went out per job, so runtime callbacks are rate-limited.
    private readonly ConcurrentDictionary<Guid, long> _lastProgressPushTicks = new();

    // Last generation phase pushed per job. A change is a milestone (unthrottled + buffered); a repeat is a step
    // update within the same phase (throttled + live-only).
    private readonly ConcurrentDictionary<Guid, string> _lastGenerationPhase = new();

    // Per-job ordered replay log for late subscribers; outlives the run and is evicted after ReplayRetention.
    private readonly ConcurrentDictionary<Guid, JobEventLog> _eventLogs = new();

    // Periodic eviction so terminal replay logs are released even when no further job ever starts: eviction in EnqueueAsync alone leaves the last jobs' logs on an
    // idle node indefinitely, because a cadence-driven sweep does not depend on another job arriving to reclaim what the previous ones left.
    private readonly ITimer _evictionTimer;

    public ImageJobCoordinator(IImageRuntime runtime,
        IGeneratedImageStore imageStore,
        IServiceScopeFactory scopeFactory,
        IImageJobEventPublisher eventPublisher,
        TimeProvider timeProvider,
        ILogger<ImageJobCoordinator> logger,
        IImageRuntimeActivityGate runtimeActivityGate,
        IGpuWorkGate gpuWorkGate,
        IGpuIdleHolderPreemption idlePreemption,
        ILlamaServerProcessSupervisor llamaSupervisor,
        IImageModelRegistry modelRegistry,
        IJobCreatedPublisher jobCreated)
    {
        ArgumentNullException.ThrowIfNull(idlePreemption);
        _idlePreemption = idlePreemption;
        ArgumentNullException.ThrowIfNull(jobCreated);
        _jobCreated = jobCreated;
        ArgumentNullException.ThrowIfNull(modelRegistry);
        _modelRegistry = modelRegistry;
        ArgumentNullException.ThrowIfNull(llamaSupervisor);
        _llamaSupervisor = llamaSupervisor;
        ArgumentNullException.ThrowIfNull(gpuWorkGate);
        _gpuWorkGate = gpuWorkGate;
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        ArgumentNullException.ThrowIfNull(imageStore);
        _imageStore = imageStore;
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(eventPublisher);
        _eventPublisher = eventPublisher;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(runtimeActivityGate);
        _runtimeActivityGate = runtimeActivityGate;
        // The callback only walks concurrent dictionaries (safe against a racing Dispose) and never throws.
        _evictionTimer = _timeProvider.CreateTimer(static state => ((ImageJobCoordinator)state!).EvictExpiredEventLogs(),
            this,
            ReplayRetention,
            ReplayRetention);
    }

    public async Task<Guid> EnqueueAsync(CreateImageJobInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateInput(input);

        // Refused at create when already absent; a model deleted after this check still fails the job when it runs. The
        // request validator does not bound the name's length, so the echo is capped.
        var model = await _modelRegistry.FindAsync(input.ModelName, cancellationToken)
                    ?? throw new ImageJobInputRejectedException($"The image model '{EchoModelName(input.ModelName)}' is not installed.");
        await ValidateEditAsync(input, model, cancellationToken);

        // A known family's default is what sd-server runs for an omitted sampler, so the stored job says what ran. An
        // unclassified model is left to sd-server's own choice and stores no sampler rather than a guessed SD1.5 one.
        if (string.IsNullOrWhiteSpace(input.Sampler) && model.Family != ImageModelFamily.Unknown)
        {
            input = input with
            {
                Sampler = ImageFamilyDefaults.For(model.Family).Sampler
            };
        }

        var jobId = Guid.NewGuid();
        var createdAt = NowUnixMs();
        if (!_runtimeActivityGate.TryAcquireJobLease(out var runtimeActivityLease))
        {
            throw new ImageRuntimeBusyException("Image generation is temporarily unavailable while the image runtime is changing.");
        }

        try
        {
            // The lease is acquired before the queued-row commit and held through the terminal transition. Enqueue and
            // runtime mutation therefore share one atomic admission point rather than a racy check-then-persist window.
            await CreateQueuedAsync(jobId, input, createdAt, cancellationToken);
            _runtimeActivityLeases[jobId] = runtimeActivityLease;
        }
        catch
        {
            runtimeActivityLease.Dispose();
            throw;
        }

        var cts = new CancellationTokenSource();
        _inFlight[jobId] = cts;

        // Create the replay log BEFORE the first push so the initial Queued event is buffered as seq 0.
        _ = GetOrCreateEventLog(jobId);
        PushStatus(jobId, ImageJobStatus.Queued, queuePosition: null, elapsedMs: null, imageId: null, ImageJobProgressDetail.None, isMilestone: true);

        EvictExpiredEventLogs();
        // The job's own pushes reach only its group; this broadcast lets a feed that never saw it re-read the list.
        await _jobCreated.PublishCreatedAsync(CreatedJobKind.ImageJob, jobId, CancellationToken.None);

        // Detached run task owns the CTS lifetime: it captures only the token (a struct) and disposes the CTS via the registry in Cleanup, so no IDisposable
        // instance is passed into an un-awaited task (CA2025), while Cancel can still signal it through the registry until then.
        var request = ToRequest(input);
        var runTask = RunJobAsync(jobId, request, input.SourceImageId, cts.Token);

        // Track the run task for the shutdown drain. If the task already completed (its Cleanup ran before this add),
        // remove it again so a finished job never lingers in the registry.
        _runTasks[jobId] = runTask;
        if (runTask.IsCompleted)
        {
            _ = _runTasks.TryRemove(jobId, out _);
        }

        return jobId;
    }

    public async Task<bool> CancelAsync(Guid jobId, CancellationToken cancellationToken)
    {
        if (!_inFlight.TryGetValue(jobId, out var cts))
        {
            // Not tracked: either finished or never existed, and only the second is a not-found.
            _ = await GetAsync(jobId, cancellationToken);
            return false;
        }

        try
        {
            await cts.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The job finished and disposed its CTS between the lookup and the cancel — nothing to cancel.
            return false;
        }

        // Record the request time best-effort; the run task drives the actual terminal transition.
        await RunStoreAsync(store => store.MarkCancellationRequestedAsync(jobId, NowUnixMs(), cancellationToken), jobId, "record cancellation request");
        return true;
    }

    public async Task<ImageJobView> GetAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageJobStore>();
        return await store.GetAsync(jobId, cancellationToken) ?? throw JobNotFound();
    }

    public async Task<ImageJobPage> ListAsync(int limit, int offset, bool activeOnly, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageJobStore>();
        var items = await store.ListAsync(limit, offset, activeOnly, cancellationToken);
        var total = await store.CountAsync(activeOnly, cancellationToken);
        return new ImageJobPage
        {
            Items = items,
            TotalCount = total
        };
    }

    public async Task<ImageJobDeleteOutcome> DeleteAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageJobStore>();

        var view = await store.GetAsync(jobId, cancellationToken) ?? throw JobNotFound();

        // Reading the status and then deleting needs no lock because terminal is a ONE-WAY door: a job's row is only ever written by its own run task, which
        // writes a terminal status once and never leaves it. A job that reads non-terminal here is refused; one that reads terminal cannot become active again.
        if (!IsTerminalStatus(view.Status))
        {
            return ImageJobDeleteOutcome.NotTerminal;
        }

        var storagePaths = await store.DeleteAsync(jobId, cancellationToken);
        if (storagePaths is null)
        {
            // Another delete won the race between the status read and this call.
            throw JobNotFound();
        }

        // Drop the replay log with the job, so a hub subscriber that arrives late replays nothing for a job that no
        // longer exists instead of the deleted job's terminal event.
        _ = _eventLogs.TryRemove(jobId, out _);

        // Rows first, blobs second, best-effort: a file that cannot be unlinked leaves an orphan on disk rather than
        // failing a delete whose rows are already gone.
        _imageStore.RemoveJobBlobs(jobId, storagePaths);
        return ImageJobDeleteOutcome.Deleted;
    }

    private static ImageNotFoundException JobNotFound() =>
        new("The image job was not found.");

    public IReadOnlyList<ImageJobStatusEvent> SnapshotBufferedEvents(Guid jobId)
    {
        return _eventLogs.TryGetValue(jobId, out var log) ? log.Snapshot() : [];
    }

    public void Dispose()
    {
        // Synchronous teardown: cancel and release without blocking on the run tasks (never sync-over-async). Any job
        // that dies before persisting a terminal state is terminalized by ImageJobStartupReconciler on the next boot.
        CancelAllInFlight();
        ReleaseDisposables();
    }

    public async ValueTask DisposeAsync()
    {
        // Graceful shutdown (the DI container prefers this path): cancel every in-flight job, then drain the run tasks for a short bound so they can persist their
        // terminal state (Cancelled) before the process exits. Anything that outlives the drain is terminalized by ImageJobStartupReconciler on the next boot, never retried.
        CancelAllInFlight();

        try
        {
            // Explicitly not propagating: this is the shutdown drain itself, so cancelling it is exactly what must
            // not happen — the per-job tokens in _inFlight were already signaled by CancelAllInFlight above.
            await Task.WhenAll(_runTasks.Values.ToArray()).WaitAsync(ShutdownDrainTimeout, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            // A wedged runtime call outlived the drain window; startup reconciliation catches the job on the next boot.
        }

        ReleaseDisposables();
    }

    // Signals every in-flight job so any run task waiting on the generation slot or inside the runtime unwinds.
    // Disposal of each CTS belongs to ReleaseDisposables (or the run task's own Cleanup, whichever gets there first).
    private void CancelAllInFlight()
    {
        foreach (var cts in _inFlight.Values)
        {
            try
            {
                // Forced sync: CancelAllInFlight is shared with Dispose(), which cannot await, and CancelAsync would
                // also move callback execution off this thread ahead of ReleaseDisposables.
#pragma warning disable MA0045 // forced sync: shared with IDisposable.Dispose (see comment above)
                cts.Cancel();
#pragma warning restore MA0045
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by its own run task; nothing to cancel.
            }
        }
    }

    private void ReleaseDisposables()
    {
        foreach (var cts in _inFlight.Values)
        {
            cts.Dispose();
        }

        _inFlight.Clear();
        _runTasks.Clear();
        foreach (var lease in _runtimeActivityLeases.Values)
        {
            lease.Dispose();
        }

        _runtimeActivityLeases.Clear();
        _generationSlot.Dispose();
        _evictionTimer.Dispose();
    }

    private async Task RunJobAsync(Guid jobId, ImageGenerationRequest request, Guid? sourceImageId, CancellationToken token)
    {
        var acquired = false;
        try
        {
            // Serialize: wait for the single generation slot. A cancel while still queued throws here — the job is
            // dropped to Cancelled WITHOUT ever calling the runtime.
            await _generationSlot.WaitAsync(token);
            acquired = true;
        }
        catch (OperationCanceledException)
        {
            await RunStoreAsync(store => store.MarkCancelledAsync(jobId, NowUnixMs(), CancellationToken.None), jobId, "mark cancelled");
            PushStatus(jobId, ImageJobStatus.Cancelled, queuePosition: null, elapsedMs: null, imageId: null, ImageJobProgressDetail.None, isMilestone: true);
            _logger.LogInformation("Operator cancelled queued image job {JobId} before generation started.", jobId);
            Cleanup(jobId);
            return;
        }
        catch (ObjectDisposedException)
        {
            // The coordinator was disposed (node shutdown) while this job was still waiting for the slot — nothing to
            // clean up beyond the registry; the job simply never ran.
            Cleanup(jobId);
            return;
        }

        IDisposable? gpuAdmission = null;
        try
        {
            token.ThrowIfCancellationRequested();

            // The source bytes are read only now, while this job holds the slot, so a queue of edits never pins their images in memory. They live in the request object
            // until the runtime has submitted them, and are never logged. A source deleted while the job waited fails it before any GPU work.
            if (sourceImageId is { } sourceId)
            {
                var source = await _imageStore.OpenReadAsync(sourceId, token);
                if (source is null)
                {
                    await FailJobAsync(jobId, new ImageJobFailure(ImageJobFailureReason.SourceImageMissing, SourceImageMissing));
                    return;
                }

                request = request.Mode == ImageEditMode.Reference
                    ? request with
                    {
                        ReferenceImage = source.Bytes
                    }
                    : request with
                    {
                        InitImage = source.Bytes
                    };
            }

            // A training run holds the whole GPU (decision #13). Admission sits here, after the slot is held and before the runtime is called: a run can begin while this job
            // still waits behind another, so this is the only point at which it is definitely about to allocate VRAM. HELD through generation — checking then releasing would let a run admit.
            gpuAdmission = await _gpuWorkGate.BeginSharedOrNullAsync(_idlePreemption, GpuWorkKind.ImageJob, token);
            if (gpuAdmission is null)
            {
                // The gate refuses an image job beside the vLLM server and the retry waited an idle one out (ADR 0005 amendment 2026-11-28): read only to name it.
                await FailJobAsync(jobId, _gpuWorkGate.Holders.Contains(GpuWorkKind.VllmServer)
                    ? new ImageJobFailure(ImageJobFailureReason.ChatModelBusy, GpuWorkHolderNotice.VllmBusyMessage)
                    : new ImageJobFailure(ImageJobFailureReason.TrainingRunning, GpuBusyMessage));
                return;
            }

            if (!await FreeLlamaServerVramAsync(jobId, token))
            {
                await FailJobAsync(jobId, new ImageJobFailure(ImageJobFailureReason.ChatModelBusy, "A chat model is still generating; wait for it to finish, then retry the image."));
                return;
            }

            var startedAt = NowUnixMs();
            await RunStoreAsync(store => store.MarkGeneratingAsync(jobId, startedAt, CancellationToken.None), jobId, "mark generating");
            PushStatus(jobId, ImageJobStatus.Generating, queuePosition: null, elapsedMs: 0, imageId: null, ImageJobProgressDetail.None, isMilestone: true);

            // Deliberately NOT Progress<T>: with no SynchronizationContext it queues callbacks to the thread pool, so ordered step reports arrive out of order and, since seq is
            // assigned here on the delivery side, a reordered pair gets ASCENDING seqs — the client's monotonic dedupe then accepts a stale step and the bar walks backwards.
            var progress = new SynchronousProgress<ImageGenProgress>(update => OnRuntimeProgress(jobId, update));
            var result = await _runtime.GenerateAsync(request, progress, token);

            // Persist the image encrypted-at-rest BEFORE marking the job succeeded.
            var imageId = Guid.NewGuid();
            await _imageStore.AddAsync(jobId,
                imageId,
                result.ImageBytes,
                new GeneratedImageMetadata
                {
                    Width = result.Width,
                    Height = result.Height
                },
                CancellationToken.None);

            var durationMs = (long)result.Duration.TotalMilliseconds;
            // The runtime reports the dimensions of the PNG it actually produced (rounded up to a multiple of 64), which
            // is what the job row must record — the requested size is not what the operator can see.
            await RunStoreAsync(store => store.MarkSucceededAsync(jobId, imageId, NowUnixMs(), durationMs, result.Width, result.Height, result.Seed, CancellationToken.None),
                jobId,
                "mark succeeded");
            PushStatus(jobId, ImageJobStatus.Succeeded, queuePosition: null, elapsedMs: durationMs, imageId: imageId, ImageJobProgressDetail.None, isMilestone: true);
        }
        catch (OperationCanceledException)
        {
            await RunStoreAsync(store => store.MarkCancelledAsync(jobId, NowUnixMs(), CancellationToken.None), jobId, "mark cancelled");
            PushStatus(jobId, ImageJobStatus.Cancelled, queuePosition: null, elapsedMs: null, imageId: null, ImageJobProgressDetail.None, isMilestone: true);
            _logger.LogInformation("Operator cancelled image job {JobId} during generation.", jobId);
        }
        catch (Exception exception)
        {
            // Sanitized: never surface a raw message (it may carry internal/model detail) and never log the prompt. A daemon death, a GPU
            // out-of-memory, a full model cap and a model unloaded at start pass the runtime's fixed, display-safe text through.
            var failure = exception switch
            {
                StableDiffusionRuntimeException { FeatureUnsupported: true } => new ImageJobFailure(ImageJobFailureReason.EditModeUnsupported, EditModeUnsupportedByRuntime),
                StableDiffusionRuntimeException { ProcessExited: true } => new ImageJobFailure(ImageJobFailureReason.ProcessExited, exception.Message),
                StableDiffusionRuntimeException { OutOfMemory: true } => new ImageJobFailure(ImageJobFailureReason.OutOfMemory, exception.Message),
                StableDiffusionRuntimeException { LoadedModelCapReached: true } => new ImageJobFailure(ImageJobFailureReason.LoadedModelCapReached, exception.Message),
                StableDiffusionRuntimeException { ModelUnloadedWhileStarting: true } => new ImageJobFailure(ImageJobFailureReason.ModelUnloadedWhileStarting, exception.Message),
                _ => new ImageJobFailure(ImageJobFailureReason.Generic, "Image generation failed.")
            };
            await FailJobAsync(jobId, failure);
            _logger.LogWarning(exception, "Image job {JobId} failed during generation.", jobId);
        }
        finally
        {
            gpuAdmission?.Dispose();
            if (acquired)
            {
                try
                {
                    _ = _generationSlot.Release();
                }
                catch (ObjectDisposedException)
                {
                    // The coordinator was disposed (node shutdown) while this job held the slot — nothing to release.
                }
            }

            Cleanup(jobId);
        }
    }

    /// <summary>
    ///     Ejects every idle llama-server process, any role, so its VRAM is free before sd-server loads its weights inside the job.
    ///     <see langword="false" /> when one is serving a request: the job is refused rather than launched into an out-of-memory.
    /// </summary>
    /// <remarks>
    ///     Uses the graceful eject the top-bar eject takes, but not as an operator: it leaves no mark, so background work may reload the model.
    ///     Busy is read first so a busy process is never marked evicting, which would refuse new chat requests for the whole drain window.
    /// </remarks>
    private async Task<bool> FreeLlamaServerVramAsync(Guid jobId, CancellationToken token)
    {
        var residents = _llamaSupervisor.ListRunningProcesses();
        if (residents.Any(static process => process.ActiveLeases > 0))
        {
            _logger.LogInformation("Image job {JobId} refused: a llama-server request is still in flight on the GPU.", jobId);
            return false;
        }

        foreach (var process in residents)
        {
            // A request starting between the list and this eject is drained for EjectDrainTimeout, then refuses the job; a non-draining try-evict on the supervisor if that bites.
            var outcome = await _llamaSupervisor.EjectAsync(process.ModelName, process.Role, force: false, token, operatorRequested: false);
            if (outcome == LlamaServerEjectOutcome.TimedOutStillBusy)
            {
                return false;
            }

            if (outcome == LlamaServerEjectOutcome.Ejected)
            {
                _logger.LogInformation("Evicted idle llama-server for model {ModelName} role {Role}: freeing VRAM for image job {JobId}.", process.ModelName, process.Role, jobId);
            }
        }

        return true;
    }

    private void OnRuntimeProgress(Guid jobId, ImageGenProgress update)
    {
        // Terminal phases are pushed by the run task after persistence. The job holds the slot and is already Generating,
        // so the daemon's own Queued (its submit, after a cold spawn's load lines) is dropped instead of rewinding the card.
        if (update.Phase is ImageGenPhase.Queued or ImageGenPhase.Completed or ImageGenPhase.Failed or ImageGenPhase.Cancelled)
        {
            return;
        }

        var elapsedMs = (long)update.Elapsed.TotalMilliseconds;
        var detail = ToProgressDetail(update);

        // A changed generation phase is a milestone; another update inside the same phase is a step tick.
        var phaseKey = detail.GenerationPhase ?? string.Empty;
        var isMilestone = !_lastGenerationPhase.TryGetValue(jobId, out var lastPhase) || !string.Equals(lastPhase, phaseKey, StringComparison.Ordinal);
        _lastGenerationPhase[jobId] = phaseKey;

        PushStatus(jobId, ImageJobStatus.Generating, queuePosition: null, elapsedMs, imageId: null, detail, isMilestone);
    }

    /// <summary>Projects a runtime observation onto the wire fields, every value passed through unchanged.</summary>
    /// <remarks>
    ///     The absent ones included: the estimate is deliberately <see langword="null" /> outside the sampling phase,
    ///     and turning that into a zero here would put a countdown on screen that reaches "0s left" and then sits
    ///     there through the whole decode.
    /// </remarks>
    private static ImageJobProgressDetail ToProgressDetail(ImageGenProgress update)
    {
        return new ImageJobProgressDetail
        {
            GenerationPhase = ToGenerationPhaseName(update.Phase),
            Step = update.Step,
            TotalSteps = update.TotalSteps,
            SecondsPerIteration = update.SecondsPerIteration,
            EstimatedRemainingMs = update.EstimatedRemaining is { } remaining ? (long)remaining.TotalMilliseconds : null
        };
    }

    /// <summary>The fine phase name, or <see langword="null" /> for the two coarse phases that carry no inner detail.</summary>
    private static string? ToGenerationPhaseName(ImageGenPhase phase)
    {
        return phase switch
        {
            ImageGenPhase.Loading or ImageGenPhase.Encoding or ImageGenPhase.Sampling or ImageGenPhase.Decoding => phase.ToString(),
            _ => null
        };
    }

    private async Task CreateQueuedAsync(Guid jobId, CreateImageJobInput input, long createdAtUtc, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IImageJobStore>();
        await store.CreateQueuedAsync(new ImageJobCreate
        {
            Id = jobId,
            ModelName = input.ModelName,
            Prompt = input.Prompt,
            NegativePrompt = input.NegativePrompt,
            Seed = input.Seed,
            Width = input.Width,
            Height = input.Height,
            Steps = input.Steps,
            Sampler = input.Sampler ?? string.Empty,
            CfgScale = input.CfgScale,
            CreatedAtUtc = createdAtUtc,
            EditMode = input.EditMode,
            SourceImageId = input.SourceImageId,
            Strength = input.Strength
        }, cancellationToken);
    }

    // Runs a persistence action in a fresh scope, swallowing failures with a warning so a detached run task never faults
    // on a best-effort status write (the status endpoint remains the authoritative hydrate either way).
    private async Task RunStoreAsync(Func<IImageJobStore, Task> action, Guid jobId, string operation)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IImageJobStore>();
            await action(store);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not {Operation} for image job {JobId}.", operation, jobId);
        }
    }

    // Records the status in the per-job replay log and broadcasts it. A milestone (the initial push, a terminal push, or a generation-phase transition) always
    // goes out and is always buffered; a step tick inside the current phase is throttled to one per ProgressPushInterval per job and is never buffered.
    private void PushStatus(Guid jobId,
        ImageJobStatus status,
        int? queuePosition,
        long? elapsedMs,
        Guid? imageId,
        ImageJobProgressDetail detail,
        bool isMilestone)
    {
        if (isMilestone)
        {
            if (status is ImageJobStatus.Queued or ImageJobStatus.Generating)
            {
                _lastProgressPushTicks[jobId] = _timeProvider.GetUtcNow().UtcTicks;
            }
            else
            {
                _lastProgressPushTicks.TryRemove(jobId, out _);
            }

            BroadcastStatus(jobId, status, queuePosition, elapsedMs, imageId, failure: null, detail, buffer: true);
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcTicks;
        var last = _lastProgressPushTicks.TryGetValue(jobId, out var ticks) ? ticks : 0L;
        if (now - last < ProgressPushInterval.Ticks)
        {
            return;
        }

        _lastProgressPushTicks[jobId] = now;
        BroadcastStatus(jobId, status, queuePosition, elapsedMs, imageId, failure: null, detail, buffer: false);
    }

    // Persists and pushes a failure. Always a terminal milestone, so it bypasses PushStatus's throttle bookkeeping.
    private async Task FailJobAsync(Guid jobId, ImageJobFailure failure)
    {
        await RunStoreAsync(store => store.MarkFailedAsync(jobId, failure.Reason, failure.SanitizedError, NowUnixMs(), CancellationToken.None), jobId, "mark failed");
        _lastProgressPushTicks.TryRemove(jobId, out _);
        BroadcastStatus(jobId, ImageJobStatus.Failed, queuePosition: null, elapsedMs: null, imageId: null, failure, ImageJobProgressDetail.None, buffer: true);
    }

    private void BroadcastStatus(Guid jobId,
        ImageJobStatus status,
        int? queuePosition,
        long? elapsedMs,
        Guid? imageId,
        ImageJobFailure? failure,
        ImageJobProgressDetail detail,
        bool buffer)
    {
        var log = GetOrCreateEventLog(jobId);
        var nowUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var isTerminal = IsTerminalStatus(status);

        // Seq is assigned for EVERY push, buffered or not, so the client's monotonic dedupe stays correct across the
        // two delivery paths; only the retention in the replay log is conditional.
        var payload = log.Append(seq => new ImageJobStatusEvent
            {
                JobId = jobId,
                Phase = status.ToString(),
                QueuePosition = queuePosition,
                ElapsedMs = elapsedMs,
                ImageId = imageId,
                SanitizedError = failure?.SanitizedError,
                FailureReason = failure?.Reason,
                OccurredAtUtc = nowUnixMs,
                Seq = seq,
                GenerationPhase = detail.GenerationPhase,
                Step = detail.Step,
                TotalSteps = detail.TotalSteps,
                SecondsPerIteration = detail.SecondsPerIteration,
                EstimatedRemainingMs = detail.EstimatedRemainingMs
            },
            isTerminal,
            nowUnixMs,
            buffer,
            out var truncated);

        if (truncated)
        {
            _logger.LogDebug("Image job {JobId} replay buffer exceeded {Cap}; dropping oldest events.", jobId, MaxBufferedEventsPerJob);
        }

        _ = PublishStatusAsync(jobId, payload);
    }

    private async Task PublishStatusAsync(Guid jobId, ImageJobStatusEvent payload)
    {
        try
        {
            // Explicitly not propagating: this is a fire-and-forget status push with no caller left to cancel it.
            await _eventPublisher.PublishStatusAsync(payload, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Could not push image-job status for {JobId}; the status endpoint still serves it.", jobId);
        }
    }

    private void Cleanup(Guid jobId)
    {
        if (_inFlight.TryRemove(jobId, out var registeredCts))
        {
            registeredCts.Dispose();
        }

        _ = _runTasks.TryRemove(jobId, out _);
        _lastProgressPushTicks.TryRemove(jobId, out _);
        _lastGenerationPhase.TryRemove(jobId, out _);
        if (_runtimeActivityLeases.TryRemove(jobId, out var runtimeActivityLease))
        {
            runtimeActivityLease.Dispose();
        }
    }

    private JobEventLog GetOrCreateEventLog(Guid jobId)
    {
        return _eventLogs.GetOrAdd(jobId, _ => new JobEventLog(MaxBufferedEventsPerJob, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()));
    }

    private void EvictExpiredEventLogs()
    {
        var nowUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var retentionMs = (long)ReplayRetention.TotalMilliseconds;

        foreach (var (jobId, log) in _eventLogs)
        {
            if (log.TerminalAtUnixMs is { } terminal && nowUnixMs - terminal >= retentionMs && !_inFlight.ContainsKey(jobId))
            {
                _ = _eventLogs.TryRemove(jobId, out _);
            }
        }
    }

    private long NowUnixMs()
    {
        return _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
    }

    private static bool IsTerminalStatus(ImageJobStatus status)
    {
        return status is ImageJobStatus.Succeeded or ImageJobStatus.Failed or ImageJobStatus.Cancelled;
    }

    private static ImageGenerationRequest ToRequest(CreateImageJobInput input)
    {
        return new ImageGenerationRequest
        {
            ModelName = input.ModelName,
            Prompt = input.Prompt,
            NegativePrompt = input.NegativePrompt,
            Seed = input.Seed,
            Width = input.Width,
            Height = input.Height,
            Steps = input.Steps,
            Sampler = input.Sampler,
            CfgScale = input.CfgScale,
            BatchCount = 1,
            Mode = input.EditMode,
            Strength = input.Strength
        };
    }

    private static string EchoModelName(string modelName) =>
        modelName.Length <= MaxEchoedModelNameLength ? modelName : modelName[..MaxEchoedModelNameLength] + "…";

    private static void ValidateInput(CreateImageJobInput input)
    {
        if (string.IsNullOrWhiteSpace(input.ModelName))
        {
            throw new ArgumentException("An image job requires a model name.", nameof(input));
        }

        if (string.IsNullOrWhiteSpace(input.Prompt))
        {
            throw new ArgumentException("An image job requires a prompt.", nameof(input));
        }

        if (input.EditMode is null)
        {
            if (input.SourceImageId is not null)
            {
                throw new ImageJobInputRejectedException("A source image requires an edit mode.");
            }
        }
        else if (input.SourceImageId is null)
        {
            throw new ImageJobInputRejectedException("An edit mode requires a source image.");
        }

        if (input.Strength is { } strength)
        {
            if (input.EditMode != ImageEditMode.Img2Img)
            {
                throw new ImageJobInputRejectedException("Strength applies only to img2img edits.");
            }

            if (strength is < 0 or > 1 || double.IsNaN(strength))
            {
                throw new ImageJobInputRejectedException("Strength must be between 0 and 1.");
            }
        }
    }

    /// <summary>
    ///     Refuses an edit the installed model does not offer, or one whose source image does not exist right now. The
    ///     source is checked again when the job runs, because it can be deleted while the job waits.
    /// </summary>
    private async Task ValidateEditAsync(CreateImageJobInput input, ImageModelRegistryEntry model, CancellationToken cancellationToken)
    {
        if (input is not { EditMode: { } mode, SourceImageId: { } sourceImageId })
        {
            return;
        }

        // The parts matter: a Qwen-Image install offers reference only when it carries the vision tower.
        if (!ImageFamilyDefaults.EditModesFor(model.Family, model.Parts.Select(static p => p.Role)).Contains(mode))
        {
            throw new ImageJobInputRejectedException("The selected model does not support this edit mode.");
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetRequiredService<IGeneratedImageRowStore>();
        if (await rows.FindAsync(sourceImageId, cancellationToken) is null)
        {
            throw new ImageJobInputRejectedException("The source image does not exist.");
        }
    }

    /// <summary>
    ///     The generation-timeline fields of one push, grouped so the status-push signature stays readable. Every field
    ///     is nullable and <see cref="None" /> is the shape used by every push the runtime did not describe (the initial
    ///     queued push and all three terminal ones).
    /// </summary>
    private sealed record ImageJobProgressDetail
    {
        public required string? GenerationPhase { get; init; }

        public required int? Step { get; init; }

        public required int? TotalSteps { get; init; }

        public required double? SecondsPerIteration { get; init; }

        public required long? EstimatedRemainingMs { get; init; }

        public static ImageJobProgressDetail None { get; } = new()
        {
            GenerationPhase = null,
            Step = null,
            TotalSteps = null,
            SecondsPerIteration = null,
            EstimatedRemainingMs = null
        };
    }

    /// <summary>A per-job ordered, bounded event log for late-subscriber replay.</summary>
    /// <remarks>
    ///     Seq assignment and append are atomic under a lock, so concurrent publishes never collide on a seq or append
    ///     out of order; <see cref="Snapshot" /> copies under the same lock for a consistent ordered view.
    /// </remarks>
    private sealed class JobEventLog
    {
        private readonly List<ImageJobStatusEvent> _events = [];
        private readonly Lock _gate = new();
        private readonly int _maxEvents;

        private long _nextSeq;

        public JobEventLog(int maxEvents, long createdAtUnixMs)
        {
            _maxEvents = maxEvents;
            CreatedAtUnixMs = createdAtUnixMs;
        }

        public long CreatedAtUnixMs { get; }

        /// <summary>Set to the terminal event's timestamp once a terminal status is buffered; drives eviction.</summary>
        public long? TerminalAtUnixMs { get; private set; }

        public ImageJobStatusEvent Append(Func<long, ImageJobStatusEvent> payloadFactory,
            bool isTerminal,
            long terminalAtUnixMs,
            bool buffer,
            out bool truncated)
        {
            lock (_gate)
            {
                // The seq is issued under the same lock whether or not the event is retained, so an unbuffered step
                // tick still occupies its own slot in the per-job ordering the client dedupes on.
                var seq = _nextSeq++;
                var payload = payloadFactory(seq);
                truncated = false;

                if (buffer)
                {
                    _events.Add(payload);
                    if (_events.Count > _maxEvents)
                    {
                        _events.RemoveAt(index: 0);
                        truncated = true;
                    }
                }

                if (isTerminal)
                {
                    TerminalAtUnixMs = terminalAtUnixMs;
                }

                return payload;
            }
        }

        public IReadOnlyList<ImageJobStatusEvent> Snapshot()
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    /// <summary>Why a job failed (translated by the UI) and the English text stored beside it.</summary>
    private readonly record struct ImageJobFailure(ImageJobFailureReason Reason, string SanitizedError);
}
