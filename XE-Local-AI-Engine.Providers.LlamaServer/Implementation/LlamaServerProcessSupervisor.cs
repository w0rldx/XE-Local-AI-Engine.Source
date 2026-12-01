namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;

/// <summary>
///     Default <see cref="ILlamaServerProcessSupervisor" />: a singleton that owns every <c>llama-server</c> child
///     process for the node and disposes them all on shutdown.
/// </summary>
/// <remarks>
///     Reuse-or-spawn per <c>(model, role)</c> behind a single-flight gate, restart-on-crash with a backoff cap,
///     localhost port allocation with collision-retry, idle-TTL and loaded-cap eviction with a background reaper,
///     per-OS tree-kill teardown, and the hybrid attach-to-external-endpoint path. Launch, tree-kill and health I/O go
///     through the <see cref="ILlamaServerProcessLauncher" /> and <see cref="ILlamaServerHealthProbe" /> seams; the
///     argument vector comes from <see cref="LlamaServerLaunchArgumentComposer.BuildLaunchSpec" />. See docs/wiki/03-local-runtime-and-providers.md.
/// </remarks>
public sealed partial class LlamaServerProcessSupervisor : ILlamaServerProcessSupervisor, IAsyncDisposable
{
    private const string NonRetryableMarker = "LlamaServer.NonRetryable";
    private const string CapabilityIncompatibleMarker = "LlamaServer.CapabilityIncompatible";
    private const string CapabilitySafeFallbackMarker = "LlamaServer.CapabilitySafeFallback";

    // Flags a readiness TIMEOUT (process alive but slow) so the restart loop retries it at most MaxReadinessTimeoutRetries times instead of the full
    // MaxRestartAttempts: a deterministically slow or large model is not a transient crash, and retrying it many times only multiplies the kill/reload thrash.
    private const string ReadinessTimeoutMarker = "LlamaServer.ReadinessTimeout";

    // The lowest llama.cpp log verbosity that emits the model-load layer-placement banner: the server default of 3 prints no placement at all, and the next level
    // up is a per-tensor firehose no sink policy makes affordable. Measured line counts: wiki 03, "Spawn attempt sequencing, startup capture and one-shot fallbacks".
    private const string PlacementProbeLogVerbosity = "4";

    /// <summary>Poll cadence for observing that in-flight inference leases have drained during a graceful eject.</summary>
    private static readonly TimeSpan LeaseDrainPollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>Base delay between crash-restart attempts; grows linearly per attempt.</summary>
    private static readonly TimeSpan RestartBackoffStep = TimeSpan.FromMilliseconds(250);

    private readonly LlamaServerRuntimeMutationGate _runtimeMutationGate;
    private readonly LlamaServerIdleReaper _reaper;
    private readonly ILlamaCppBinaryManager _binaryManager;
    private readonly ILlamaServerCapabilityManifestProbe _capabilityManifestProbe;

    // Single-flight ensure-running gate, one semaphore per (model, role) key. Held only for the short reuse/decision
    // section, NOT for the whole spawn — the spawn itself runs detached (see _inflightSpawns).
    private readonly ConcurrentDictionary<ProcessKey, SemaphoreSlim> _ensureGates = new();

    // WHICH logical call flow is the exclusive profiling operation that pinned a process, and which process it pinned.
    // Set only around the body callback, so it identifies that operation's OWN re-entrant calls and nobody else's.
    private readonly AsyncLocal<ExclusiveProfilingScope?> _exclusiveProfiling = new();

    // The in-flight, DETACHED spawn task per (model, role) key: exactly one runs per key, removing itself on completion (success or failure) so the next ensure
    // retries fresh. A caller awaits it but never owns its lifetime — cancelling its own wait deliberately leaves the load running, warm for the next send.
    private readonly ConcurrentDictionary<ProcessKey, InflightSpawn> _inflightSpawns = new();
    private readonly LlamaServerExternalEndpointOptions _externalEndpoints;
    private readonly ILlamaServerHealthProbe _healthProbe;
    private readonly ILlamaFitParamsRunner _fitParamsRunner;
    private readonly ILlamaServerLaunchPolicy _launchPolicy;
    private readonly IProcessContextAllocationResolver _allocationResolver;
    private readonly IProcessLaunchAdmissionRegistry _launchAdmissions;
    private readonly ILogger<LlamaServerProcessSupervisor> _logger;
    private readonly ILlamaServerProcessLauncher _launcher;
    private readonly ILlamaCppSourceBuildActivity _sourceBuildActivity;
    private readonly IGgufModelStore _modelStore;
    private readonly LlamaServerSupervisorOptions _options;
    private readonly IInferenceProfileResolver _profileResolver;

    // One running process per (model, role) key.
    private readonly ConcurrentDictionary<ProcessKey, RunningProcess> _processes = new();
    private readonly Task _reaperLoop;

    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TimeProvider _timeProvider;
    private readonly IGpuVariantSelector _variantSelector;
    private readonly TaskScheduler _detachedSpawnScheduler;

    // Per-spawn identity receipts under the node data directory, so the next start can reap this node's orphans wherever the binary lives. Disabled
    // (a pass-through) off Linux and in provider-only hosts and tests that pass none.
    private readonly ProcessSpawnReceiptStore _spawnReceipts;

    // The process-wide GPU-load admission gate. GPU-backed spawns serialize their spawn-through-readiness window
    // through it (shared with the image supervisor) so two --fit loads never read the same free-VRAM snapshot at once.
    private readonly IGpuModelLoadAdmission _loadAdmission;

    // Node-wide record of measured GPU layer placement. Written here as models load, read by the operator-facing
    // runtime device audit; the composition root injects the singleton both sides share.
    private readonly ILlamaLayerPlacementReport _layerPlacementReport;
    private readonly ILlamaServerLoadTelemetry _loadTelemetry;

    // Capacity admission for cold embedding / reranker spawns; null in provider-only hosts and tests (no gate, today's behavior).
    private readonly ILlamaServerPooledLaunchAdmission? _pooledLaunchAdmission;

    // Ticked after every change CheckHealthAsync shows: registration, detach, a lease taken or released, an ensure and a process's own exit.
    private readonly IRuntimeResidencyChangeNotifier _residencyNotifier;

    // Global free VRAM around an admitted GPU load, to detect a child over its booking; null in provider-only hosts and tests (no detection).
    private readonly ILiveMemorySampler? _liveMemorySampler;

    /// <summary>
    ///     Creates a supervisor over the supplied collaborators. The reaper loop starts immediately. Constructed via DI
    ///     (same-assembly factory) or in tests — the launcher/health-probe seams are internal, so the ctor is internal.
    /// </summary>
    internal LlamaServerProcessSupervisor(ILlamaCppBinaryManager binaryManager,
        IGpuVariantSelector variantSelector,
        IGgufModelStore modelStore,
        ILlamaServerProcessLauncher launcher,
        ILlamaServerHealthProbe healthProbe,
        ILlamaServerCapabilityManifestProbe capabilityManifestProbe,
        LlamaServerSupervisorOptions options,
        IInferenceProfileResolver profileResolver,
        ILlamaServerLaunchPolicy launchPolicy,
        TimeProvider timeProvider,
        LlamaServerExternalEndpointOptions? externalEndpoints = null,
        ILogger<LlamaServerProcessSupervisor>? logger = null,
        IGpuModelLoadAdmission? loadAdmission = null,
        ILlamaCppSourceBuildActivity? sourceBuildActivity = null,
        ILlamaFitParamsRunner? fitParamsRunner = null,
        IProcessContextAllocationResolver? allocationResolver = null,
        ILlamaLayerPlacementReport? layerPlacementReport = null,
        IProcessLaunchAdmissionRegistry? launchAdmissions = null,
        ILlamaServerLoadTelemetry? loadTelemetry = null,
        TaskScheduler? detachedSpawnScheduler = null,
        ProcessSpawnReceiptStore? spawnReceipts = null,
        ILlamaServerPooledLaunchAdmission? pooledLaunchAdmission = null,
        IRuntimeResidencyChangeNotifier? residencyNotifier = null,
        IGpuIdleHolderPreemption? idlePreemption = null,
        ILiveMemorySampler? liveMemorySampler = null)
    {
        ArgumentNullException.ThrowIfNull(binaryManager);
        _binaryManager = binaryManager;
        ArgumentNullException.ThrowIfNull(variantSelector);
        _variantSelector = variantSelector;
        ArgumentNullException.ThrowIfNull(modelStore);
        _modelStore = modelStore;
        ArgumentNullException.ThrowIfNull(launcher);
        _launcher = launcher;
        ArgumentNullException.ThrowIfNull(healthProbe);
        _healthProbe = healthProbe;
        ArgumentNullException.ThrowIfNull(capabilityManifestProbe);
        _capabilityManifestProbe = capabilityManifestProbe;
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _options.Validate();
        ArgumentNullException.ThrowIfNull(profileResolver);
        _profileResolver = profileResolver;
        ArgumentNullException.ThrowIfNull(launchPolicy);
        _launchPolicy = launchPolicy;
        _allocationResolver = allocationResolver ?? new DefaultProcessContextAllocationResolver(new LlamaServerLaunchPolicyOptions());
        _launchAdmissions = launchAdmissions ?? new ProcessLaunchAdmissionRegistry();
        _externalEndpoints = externalEndpoints ?? new LlamaServerExternalEndpointOptions();
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _logger = logger ?? NullLogger<LlamaServerProcessSupervisor>.Instance;

        // The map is fixed at DI time, so this states once per start what an attached embedding endpoint must run.
        foreach (var modelName in _externalEndpoints.EmbeddingEndpointsByModel.Keys)
        {
            var profile = EmbeddingModelProfile.For(modelName);
            _logger.LogInformation("Attached embedding endpoint for {ModelName}: profile {ProfileId} expects {Pooling} pooling; the node cannot verify it.",
                modelName, profile.Id, profile.Pooling);
        }

        _detachedSpawnScheduler = detachedSpawnScheduler ?? TaskScheduler.Default;
        _spawnReceipts = spawnReceipts ?? new ProcessSpawnReceiptStore(nodeDataRoot: null, "llama-server", _logger);

        // Absent a wired gate (a provider-only host / test), default to the no-op floor so GPU-load serialization is
        // simply off — the composition root injects the real, metric-emitting singleton shared with the image supervisor.
        _loadAdmission = loadAdmission ?? new NoOpGpuModelLoadAdmission();
        _sourceBuildActivity = sourceBuildActivity ?? new LlamaCppSourceBuildActivity();
        _fitParamsRunner = fitParamsRunner ?? new LlamaFitParamsProcessRunner();

        // A private instance keeps a provider-only host (or a test) self-satisfying; the composition root injects the
        // shared singleton so what this supervisor observes is what the runtime audit reports.
        _layerPlacementReport = layerPlacementReport ?? new LlamaLayerPlacementReport();
        _loadTelemetry = loadTelemetry ?? new NullLlamaServerLoadTelemetry();
        _pooledLaunchAdmission = pooledLaunchAdmission;
        _residencyNotifier = residencyNotifier ?? NullRuntimeResidencyChangeNotifier.Instance;
        _liveMemorySampler = liveMemorySampler;

        _runtimeMutationGate = new LlamaServerRuntimeMutationGate(typeof(LlamaServerProcessSupervisor), _shutdownCts.Token, idlePreemption);
        _reaper = new LlamaServerIdleReaper(_processes,
            new LlamaServerPortAllocator(_options),
            _layerPlacementReport,
            _options,
            _timeProvider,
            _logger,
            _residencyNotifier,
            _loadTelemetry,
            _pooledLaunchAdmission);

        _reaperLoop = Task.Run(() => _reaper.ReapIdleLoopAsync(_shutdownCts.Token), _shutdownCts.Token);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_runtimeMutationGate.TryMarkDisposed())
        {
            return;
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _reaperLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        await _runtimeMutationGate.WaitForOperationsDrainedAsync().ConfigureAwait(false);

        // No new operation can enter after the disposed flag is latched, and the separate operation barrier above proves every admitted operation has finished:
        // own the runtime gate exclusively through teardown and dispose it in-place.
        await _runtimeMutationGate.EnterExclusiveForTeardownAsync().ConfigureAwait(false);
        var inflightSpawns = _inflightSpawns.Values.Select(static inflight => inflight.Task).ToArray();

        try
        {
            await Task.WhenAll(inflightSpawns).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Cancellation or failure is expected during shutdown, and completion is published only after each detached spawn has removed its registry entry
            // and released its launch ticket, so reaching here is cleanup-safe.
            _logger.LogDebug(ex, "One or more detached llama-server spawns ended while the supervisor was shutting down.");
        }

        foreach (var (key, running) in _processes.ToArray())
        {
            if (_reaper.DetachProcess(key, running) is { } detached)
            {
                if (!detached.Handle.HasExited)
                {
                    _reaper.RecordUnload(key, LlamaServerUnloadReason.Shutdown);
                }

                LlamaServerIdleReaper.KillDetachedProcess(detached);
            }
        }

        // One last kill for a vetoed child never seen to exit; one that still lives stays undisposed, so its spawn receipt lets the next start reap it.
        await _reaper.RetryUnconfirmedKillsAsync().ConfigureAwait(false);
        _reaper.Dispose();
        foreach (var gate in _ensureGates.Values)
        {
            gate.Dispose();
        }

        _shutdownCts.Dispose();
        _runtimeMutationGate.Dispose();
    }

    /// <inheritdoc />
    public Task<LlamaServerEndpoint> EnsureRunningAsync(string modelName, ModelRole role, CancellationToken ct) =>
        EnsureRunningAsync(modelName, role, ModelResidencyIntent.Interactive, ct);

    /// <inheritdoc />
    public async Task<LlamaServerEndpoint> EnsureRunningAsync(string modelName, ModelRole role, ModelResidencyIntent intent, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _runtimeMutationGate.BeginOperation();
        try
        {
            EnsureDecision decision;

            // SHARED: this section orders against operator runtime mutations, not against other ensures. Everything it touches is already concurrency-safe — the
            // reuse probe claim is a CAS, the spawn decision runs under the per-key _ensureGates single-flight, the tables are concurrent — so ensures run side by side.
            await _runtimeMutationGate.EnterSharedAsync(ct).ConfigureAwait(false);
            try
            {
                // Hybrid attach: a configured external endpoint short-circuits spawn/supervision entirely.
                var external = _externalEndpoints.Resolve(modelName, role);
                if (external is not null)
                {
                    return new LlamaServerEndpoint
                    {
                        ModelName = modelName,
                        Role = role,
                        BaseAddress = external
                    };
                }

                if (_sourceBuildActivity.ActiveBuildId is not null)
                {
                    throw new LlamaRuntimeException("A llama.cpp source build is in progress; wait for it to complete before starting a local model.");
                }

                var key = new ProcessKey(modelName, role);

                // Re-entrancy: an exclusive profiling operation holds this key's single-flight gate across its WHOLE body callback, so the body's own ensure must be
                // answered from the pinned process — routed into the exclusion below it would park on a semaphore its own frame holds. Other callers still queue.
                var ownProfilingProcess = GetOwnExclusiveProfilingProcess(key, out var isOwnProfilingFlow);
                if (isOwnProfilingFlow)
                {
                    // Never fall through from here: the gate is held by this flow's own frame, so a pinned process that
                    // exited during the body fails with the classified non-retryable error rather than waiting forever.
                    if (ownProfilingProcess is null)
                    {
                        throw NonRetryable("The llama-server process this exclusive measurement spawned is no longer running.");
                    }

                    ownProfilingProcess.MarkUsed(_timeProvider.GetUtcNow());
                    return ownProfilingProcess.Endpoint;
                }

                // Fast path: an already-running, live process is reused without taking the spawn gate, subject to a rate-limited liveness probe so a wedged (alive
                // but unresponsive) one is respawned. A profiling-owned process is never handed out — its teardown evicts unconditionally and would kill the reuse.
                if (_processes.TryGetValue(key, out var existing) && !existing.Handle.HasExited && !existing.IsProfilingOwned)
                {
                    var reused = await ReuseOrNullAsync(key, existing, intent, ct).ConfigureAwait(false);
                    if (reused is not null)
                    {
                        return reused;
                    }
                }

                // Decide (under the single-flight gate, held only briefly) between a reuse and joining/starting the DETACHED
                // spawn, then await the spawn WITHOUT binding its lifetime to this caller's token.
                decision = await DecideEnsureAsync(key, intent, ct).ConfigureAwait(false);
                if (decision.Reused is { } reusedEndpoint)
                {
                    return reusedEndpoint;
                }
            }
            finally
            {
                _runtimeMutationGate.ExitShared();
            }

            // DecideEnsureAsync has registered the detached task in _inflightSpawns, so the mutation ordering gate is released before readiness completes: a mutation
            // attempt observes the in-flight spawn and returns null instead of waiting, while a lease already holding the gate still keeps this ensure from here.
            var running = await AwaitDetachedSpawnAsync(decision.SpawnTask!, ct).ConfigureAwait(false);

            // Backstops the join-time clear in DecideEnsureAsync for a join that raced the spawn's registration.
            if (intent != ModelResidencyIntent.Transient)
            {
                running.ClearTransient();
            }

            return running.Endpoint;
        }
        finally
        {
            _runtimeMutationGate.EndOperation();

            // Any ensure may have moved LastUsedUtc or cleared IsTransient on the process it reused or joined.
            _residencyNotifier.NotifyChanged();
        }
    }

    /// <inheritdoc />
    public Task<ILlamaServerRuntimeMutationLease?> AcquireRuntimeMutationLeaseOrNullAsync(CancellationToken ct, bool raisesDemand = true)
    {
        // A live, in-flight or held vetoed process blocks the mutation: swapping the runtime binaries under a loaded model would
        // pull them out from under it.
        return _runtimeMutationGate.AcquireLeaseOrNullAsync(() => _processes.Values.Any(static process => !process.Handle.HasExited) || !_inflightSpawns.IsEmpty || _reaper.HasUnconfirmedKills,
            raisesDemand,
            ct);
    }

    /// <inheritdoc />
    public bool IsKeepWarmSuppressed()
    {
        return _runtimeMutationGate.IsMutationActive;
    }

    /// <inheritdoc />
    public bool HasRuntimeGateWaiters()
    {
        return _runtimeMutationGate.HasWaiters;
    }

    internal int CountInflightSpawns() =>
        _inflightSpawns.Count;

    /// <summary>The registered process for a key, or <see langword="null" />. Test seam for process-state assertions.</summary>
    internal RunningProcess? GetRegisteredProcess(string modelName, ModelRole role) =>
        _processes.TryGetValue(new ProcessKey(modelName, role), out var running) ? running : null;

    /// <summary>
    ///     The process the CALLER's own exclusive profiling operation pinned for <paramref name="key" />, or
    ///     <see langword="null" /> when this flow pinned none, or no longer owns what it pinned.
    /// </summary>
    /// <remarks>
    ///     Matched on the process INSTANCE as well as the key, so a marker that outlived the process it named can never
    ///     hand out a replacement this flow never pinned. <paramref name="isOwnFlow" /> reports the KEY match alone: a
    ///     caller that must not touch the per-key gate, because its own frame holds it, has to know it is inside the
    ///     body even when the pinned process is gone.
    /// </remarks>
    private RunningProcess? GetOwnExclusiveProfilingProcess(ProcessKey key, out bool isOwnFlow)
    {
        var scope = _exclusiveProfiling.Value;
        if (scope is not { IsActive: true } || !scope.Key.Equals(key))
        {
            isOwnFlow = false;
            return null;
        }

        isOwnFlow = true;
        return _processes.TryGetValue(key, out var running) && ReferenceEquals(running, scope.Process) && !running.Handle.HasExited
            ? running
            : null;
    }

    /// <summary>
    ///     The single-flight decision, taken under the per-key gate held only briefly: reuse a now-registered process,
    ///     or return the shared DETACHED spawn task, creating it if none is in flight.
    /// </summary>
    /// <remarks>
    ///     The gate is released before the caller awaits the spawn, so a caller cancelling its wait cannot leave the
    ///     gate held; because the spawn is the shared <see cref="_inflightSpawns" /> task, concurrent callers still
    ///     spawn exactly once.
    /// </remarks>
    private async Task<EnsureDecision> DecideEnsureAsync(ProcessKey key, ModelResidencyIntent intent, CancellationToken ct)
    {
        var gate = _ensureGates.GetOrAdd(key, static _ => new SemaphoreSlim(initialCount: 1, maxCount: 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var decision = await TryDecideEnsureUnderGateAsync(key, intent, ct).ConfigureAwait(false);
                if (decision.Refused is not { } refused)
                {
                    return decision;
                }

                // Publication refused that spawn: never join it, wait for its cleanup and decide afresh.
                await WaitForRefusedSpawnAsync(refused.Task, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>One pass of <see cref="DecideEnsureAsync" />, under the per-key gate; a spawn whose publication was refused comes back for the caller to wait out.</summary>
    private async Task<EnsureDecision> TryDecideEnsureUnderGateAsync(ProcessKey key, ModelResidencyIntent intent, CancellationToken ct)
    {
        // Re-check under the gate — a detached spawn may have registered a live process while we waited (it
        // registers into _processes before removing itself from _inflightSpawns, so a reuse here never misses it).
        _processes.TryGetValue(key, out var existing);

        // Profiling holds this same gate through its own teardown, so a profiling-owned entry cannot be seen here. The reuse arm is guarded anyway; the reap
        // below deliberately is NOT, so that if the invariant ever breaks a lingering entry is still torn down rather than orphaning its child process.
        var profilingOwned = existing is { IsProfilingOwned: true };

        if (existing is not null && !existing.Handle.HasExited && !profilingOwned)
        {
            var reused = await ReuseOrNullAsync(key, existing, intent, ct).ConfigureAwait(false);
            if (reused is not null)
            {
                return new EnsureDecision(reused, SpawnTask: null);
            }
        }

        // A crashed/exited/wedged process lingering under this key is reaped before respawn (a wedged one was already
        // torn down by ReuseOrNullAsync; RemoveProcessAsync is idempotent on the instance so the extra call is a no-op).
        if (existing is not null)
        {
            await _reaper.RemoveProcessAsync(key, existing).ConfigureAwait(false);
        }

        // Join the in-flight detached spawn or start one. The gate is held, so two callers never start two spawns for
        // the same key.
        if (_inflightSpawns.TryGetValue(key, out var inflight))
        {
            return Join(inflight);
        }

        // Above capacity admission and both of its early returns: a Background launch of an operator-ejected key is refused before anything is booked.
        var qualifiedAtGeneration = QualifyNewLaunch(key, intent);

        // Cold launches pass the capacity gate here, after the reuse and join arms, so N concurrent cold ensures decide once and a resident model never does.
        var capacityReservation = await AdmitPooledLaunchAsync(key, intent, ct).ConfigureAwait(false);
        IProcessLaunchTicket? launchTicket = null;
        try
        {
            if (!_launchAdmissions.TryBeginLaunch(key.ModelName, key.Role, out var admission, out launchTicket))
            {
                throw AdmissionRefused("The requested local model launch conflicts with another in-flight admission.");
            }

            var started = CreateDetachedSpawn(admission, launchTicket, capacityReservation, intent, qualifiedAtGeneration);
            if (!_inflightSpawns.TryAdd(key, started))
            {
                return Join(_inflightSpawns[key]);
            }

            // The published immutable in-flight record now owns the ticket and the reservation. Clear the locals before starting the
            // detached work so the finally below cannot release a successfully transferred reference.
            launchTicket = null;
            capacityReservation = null;
            try
            {
                StartDetachedSpawn(key, started);
                return new EnsureDecision(Reused: null, started.Task);
            }
            catch
            {
                _inflightSpawns.TryRemove(new KeyValuePair<ProcessKey, InflightSpawn>(key, started));
                started.LaunchTicket.Dispose();
                started.CapacityReservation?.Dispose();
                throw;
            }
        }
        finally
        {
            // Ticket first, reservation second: the reverse order transiently leaves an orphaned registry entry, a global blocker.
            launchTicket?.Dispose();
            capacityReservation?.Dispose();
        }

        // The spawn's admission was decided once, by the caller that started it; a joiner never re-admits it.
        EnsureDecision Join(InflightSpawn joined) =>
            TryJoinInflightSpawn(key, joined, intent)
                ? new EnsureDecision(Reused: null, joined.Task)
                : new EnsureDecision(Reused: null, SpawnTask: null)
                {
                    Refused = joined
                };
    }

    /// <summary>
    ///     Starts the detached spawn for <paramref name="launchTicket" /> on its OWN lifetime — the shutdown token, never a
    ///     caller's — so the load runs to completion whether or not a waiting caller cancels.
    /// </summary>
    /// <remarks>
    ///     The spawn registers the process into <see cref="_processes" /> (inside <see cref="SpawnCoreAsync" />) BEFORE
    ///     this task removes itself from <see cref="_inflightSpawns" />, so a concurrent reuse-check never sees "neither
    ///     in-flight nor registered". On failure the spawn tears down its own half-started child and the in-flight entry
    ///     is dropped, so the next ensure retries fresh.
    /// </remarks>
    private static InflightSpawn CreateDetachedSpawn(ProcessLaunchAdmission? admission,
        IProcessLaunchTicket launchTicket,
        IDisposable? capacityReservation,
        ModelResidencyIntent intent,
        long? qualifiedAtGeneration)
    {
        var completion = new TaskCompletionSource<RunningProcess>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = completion.Task;

        // Guarantees a faulted detached spawn is observed even when every waiting caller abandoned its wait (all cancelled, or shutdown cancelled the spawn), so it
        // can never surface as an UnobservedTaskException. Awaiting callers still receive the exception — this continuation only marks it observed.
        _ = task.ContinueWith(static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return new InflightSpawn
        {
            Completion = completion,
            Admission = admission,
            LaunchTicket = launchTicket,
            CapacityReservation = capacityReservation,
            Intent = intent,
            IsTransient = intent == ModelResidencyIntent.Transient,
            QualifiedAtGeneration = qualifiedAtGeneration
        };
    }

    private void StartDetachedSpawn(ProcessKey key, InflightSpawn inflight)
    {
        _ = Task.Factory.StartNew(async () =>
            {
                RunningProcess? running = null;
                Exception? failure = null;
                try
                {
                    running = await SpawnWithRestartAsync(key, inflight.Admission, inflight.Intent, _shutdownCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    // Remove THIS record (key+value). A published one leaves first, so a caller finding its process gone decides afresh; a failed or refused
                    // one stays until its ticket and reservation are released, so a caller meeting it joins or waits instead of tripping TryBeginLaunch's conflict.
                    var record = new KeyValuePair<ProcessKey, InflightSpawn>(key, inflight);
                    if (failure is null && !inflight.IsRefused)
                    {
                        _inflightSpawns.TryRemove(record);
                    }

                    try
                    {
                        try
                        {
                            inflight.LaunchTicket.Dispose();
                        }
                        finally
                        {
                            inflight.CapacityReservation?.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        // Logged on its own: the waiters get the spawn's own outcome, never this cleanup fault.
                        _logger.LogWarning(ex, "Releasing the launch admission of model {ModelName} role {Role} failed.", key.ModelName, key.Role);
                    }
                    finally
                    {
                        _inflightSpawns.TryRemove(record);
                    }
                }

                if (failure is not null)
                {
                    inflight.Completion.SetException(failure);
                }
                else
                {
                    inflight.Completion.SetResult(running!);
                }
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            _detachedSpawnScheduler).Unwrap();
    }

    /// <summary>
    ///     Awaits the shared detached spawn with the CALLER's token, but never cancels the spawn itself.
    /// </summary>
    /// <remarks>
    ///     A cancelled caller merely abandons its wait (its <see cref="OperationCanceledException" /> propagates) while
    ///     the load continues in the background and the model becomes warm for the next send. INVARIANT: caller
    ///     cancellation never aborts an in-flight model load.
    /// </remarks>
    private static Task<RunningProcess> AwaitDetachedSpawnAsync(Task<RunningProcess> spawnTask, CancellationToken ct)
    {
        return spawnTask.WaitAsync(ct);
    }

    /// <summary>
    ///     Runs the capacity admission for a cold launch: the pooled-role hook, or the chat hook, which may unload idle chat
    ///     models unless the launch is <see cref="ModelResidencyIntent.Background" />. <see langword="null" /> for a host
    ///     with no gate wired and for a chat launch a caller already admitted.
    /// </summary>
    /// <remarks>
    ///     A refusal is a capacity policy outcome, not a crash, so it is re-flagged non-retryable and surfaces to the caller
    ///     before any launcher call.
    /// </remarks>
    private async Task<IDisposable?> AdmitPooledLaunchAsync(ProcessKey key, ModelResidencyIntent intent, CancellationToken ct)
    {
        if (_pooledLaunchAdmission is null)
        {
            return null;
        }

        // A caller that ran its own decision (a sub-agent dispatch) published the admission this launch consumes; deciding again would reject on it.
        if (key.Role == ModelRole.Chat && _launchAdmissions.Snapshot(key.ModelName, key.Role).HasRequestedKey)
        {
            _logger.LogInformation("Chat launch of model {ModelName} uses the admission its caller already published; no second capacity decision.",
                key.ModelName);
            return null;
        }

        try
        {
            return key.Role == ModelRole.Chat
                ? await _pooledLaunchAdmission.AdmitChatAsync(key.ModelName,
                                                  mayUnloadIdleModels: intent != ModelResidencyIntent.Background,
                                                  (protectedModels, token) => EvictIdleChatForMemoryAsync(key, protectedModels, token),
                                                  ct)
                                              .ConfigureAwait(false)
                : await _pooledLaunchAdmission.AdmitAsync(key.ModelName, key.Role, ct).ConfigureAwait(false);
        }
        catch (LlamaRuntimeException ex)
        {
            ex.Data[NonRetryableMarker] = true;
            _logger.LogWarning("Capacity refused a {Role} llama-server launch for model {ModelName}: {Reason}", key.Role, key.ModelName, ex.Message);
            throw;
        }
    }

    /// <summary>The chat hook's eviction callback: unloads one idle chat process for <paramref name="requesting" />'s load, or names one only a lease kept.</summary>
    private async Task<IdleChatEvictionResult> EvictIdleChatForMemoryAsync(ProcessKey requesting, IReadOnlyCollection<string> protectedModels, CancellationToken ct)
    {
        var (evicted, busy) = await _reaper.TryEvictIdleChatForMemoryAsync(requesting, protectedModels, ct).ConfigureAwait(false);
        return new IdleChatEvictionResult(Describe(evicted), Describe(busy));

        static string? Describe(ProcessKey? key) =>
            key is { } k ? $"'{k.ModelName}' ({k.Role})" : null;
    }

    /// <summary>
    ///     The outcome of one decision pass: a reused endpoint, the shared detached spawn task, or (both null) a spawn whose
    ///     publication was refused, which <see cref="DecideEnsureAsync" /> waits out and decides again.
    /// </summary>
    private readonly record struct EnsureDecision(LlamaServerEndpoint? Reused, Task<RunningProcess>? SpawnTask)
    {
        /// <summary>The in-flight spawn whose publication was refused, for the caller to wait out before deciding again; otherwise null.</summary>
        public InflightSpawn? Refused { get; init; }
    }

    /// <summary>
    ///     Marks the caller's flow as the exclusive profiling operation that pinned <see cref="Process" /> for
    ///     <see cref="Key" />.
    /// </summary>
    /// <remarks>
    ///     Carried in an <see cref="AsyncLocal{T}" /> set only around the body callback, so it identifies that
    ///     operation's OWN re-entrant calls and nobody else's. <see cref="IsActive" /> is cleared before the body's flow
    ///     unwinds: work the body DETACHED (fire-and-forget, <c>Task.Run</c>) inherited this execution context and would
    ///     otherwise still resolve as the owning flow after teardown removed the process. Cleared, such work queues on
    ///     the per-key gate and spawns its own process, exactly as any other caller does.
    /// </remarks>
    private sealed class ExclusiveProfilingScope
    {
        private int _inactive;

        public ExclusiveProfilingScope(ProcessKey key, RunningProcess process)
        {
            Key = key;
            Process = process;
        }

        public ProcessKey Key { get; }

        public RunningProcess Process { get; }

        public bool IsActive => Volatile.Read(ref _inactive) == 0;

        public void Deactivate()
        {
            Interlocked.Exchange(ref _inactive, value: 1);
        }
    }

    private sealed record InflightSpawn
    {
        private int _transient;

        public required TaskCompletionSource<RunningProcess> Completion { get; init; }

        public required ProcessLaunchAdmission? Admission { get; init; }

        public required IProcessLaunchTicket LaunchTicket { get; init; }

        /// <summary>The pooled-role capacity reservation, released after <see cref="LaunchTicket" /> when the spawn settles.</summary>
        public required IDisposable? CapacityReservation { get; init; }

        /// <summary>The starting caller's intent; like the admission, a joiner never changes it (a background spawn never evicts a chat process at the cap).</summary>
        public required ModelResidencyIntent Intent { get; init; }

        /// <summary>Whether the process this spawn registers starts transient: a transient request started it and no interactive caller joined.</summary>
        /// <remarks>Read once, at registration, so a transient caller that cancels its wait still leaves a transient process: the spawn outlives its callers.</remarks>
        public bool IsTransient
        {
            get => Volatile.Read(ref _transient) != 0;
            init => _transient = value ? 1 : 0;
        }

        /// <summary>The eject generation the latest user-waited initiator or joiner saw; null while only Background callers wait. Under the eject-mark lock.</summary>
        public long? QualifiedAtGeneration { get; set; }

        /// <summary>Set when publication was refused, after which the record accepts no joins. Under the eject-mark lock.</summary>
        public bool IsRefused { get; set; }

        public Task<RunningProcess> Task => Completion.Task;

        public void ClearTransient()
        {
            Volatile.Write(ref _transient, value: 0);
        }
    }

    /// <summary>
    ///     Reuse decision for an already-registered, not-yet-exited process: hands back its endpoint when it is healthy
    ///     enough, or returns <see langword="null" /> after tearing it down when it is wedged.
    /// </summary>
    /// <remarks>
    ///     Wedged means alive but unresponsive to
    ///     <see cref="LlamaServerSupervisorOptions.MaxReuseLivenessFailures" /> consecutive liveness probes. The probe is
    ///     rate-limited to at most one per <see cref="LlamaServerSupervisorOptions.ReuseLivenessProbeInterval" /> per
    ///     process, so the hot path stays cheap — between probes the endpoint is reused with no HTTP.
    /// </remarks>
    private async Task<LlamaServerEndpoint?> ReuseOrNullAsync(ProcessKey key, RunningProcess existing, ModelResidencyIntent intent, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();

        // Rate limit: only the caller that wins the probe claim issues the HTTP probe this interval; every other caller
        // (and every reuse inside the interval) is handed the endpoint immediately with no probe.
        if (!existing.TryClaimLivenessProbe(now, _options.ReuseLivenessProbeInterval))
        {
            existing.MarkUsed(now, intent);
            return existing.Endpoint;
        }

        var baseAddress = existing.Endpoint.BaseAddress;
        var responsive = await ProcessLivenessProbe.CheckResponsiveWithinAsync(token => _healthProbe.CheckResponsiveAsync(baseAddress, token),
                                                       _options.ReuseLivenessProbeTimeout,
                                                       ct)
                                                   .ConfigureAwait(false);
        if (responsive)
        {
            existing.ResetLivenessFailures();
            existing.MarkUsed(_timeProvider.GetUtcNow(), intent);
            return existing.Endpoint;
        }

        // A failed probe: count it. Under the threshold the process is still handed out — a single transient probe
        // failure must never tear down a busy server. At/above the threshold it is treated as wedged.
        var failures = existing.RecordLivenessFailure();
        if (failures < _options.MaxReuseLivenessFailures)
        {
            existing.MarkUsed(_timeProvider.GetUtcNow(), intent);
            return existing.Endpoint;
        }

        // Wedged: alive but failing the liveness probe N consecutive times, so every reuse refreshes LastUsedUtc and the idle reaper never sees it. Tear it down
        // here so the caller respawns a fresh server instead of being handed the hung endpoint forever.
        _logger.LogWarning("llama-server for model {ModelName} role {Role} is wedged ({Failures} consecutive failed liveness probes); tree-killing to respawn.",
            key.ModelName, key.Role, failures);
        await _reaper.RemoveProcessAsync(key, existing).ConfigureAwait(false);
        return null;
    }

    /// <inheritdoc />
    public Task<T> RunExclusiveProfilingAsync<T>(string modelName,
        ModelRole role,
        ResolvedLaunchArguments launchArgs,
        bool enableMetrics,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        CancellationToken ct,
        Func<CancellationToken, Task<LlamaServerProfilingVramSnapshot>>? captureVramBeforeSpawn = null) =>
        RunExclusiveProfilingCoreAsync(modelName,
            role,
            (_, _) => Task.FromResult(launchArgs),
            launchArgs.ExploreMode,
            enableMetrics,
            body,
            captureVramBeforeSpawn,
            benchmarkPolicy: null,
            ct);

    /// <inheritdoc />
    public Task<T> RunExclusiveBenchmarkAsync<T>(string modelName,
        ModelRole role,
        ResolvedLaunchArguments launchArgs,
        LlamaServerBenchmarkLaunchPolicy launchPolicy,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launchPolicy);
        if (!launchPolicy.IsSupported)
        {
            throw new ArgumentException("The frozen benchmark launch policy is unsupported.", nameof(launchPolicy));
        }

        return RunExclusiveProfilingCoreAsync(modelName,
            role,
            (_, _) => Task.FromResult(launchArgs),
            launchArgs.ExploreMode,
            enableMetrics: false,
            body,
            captureVramBeforeSpawn: null,
            launchPolicy,
            ct);
    }

    private async Task<T> RunExclusiveProfilingCoreAsync<T>(string modelName,
        ModelRole role,
        Func<GpuVariant, CancellationToken, Task<ResolvedLaunchArguments>> resolveArgs,
        bool applyLaunchPolicy,
        bool enableMetrics,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        Func<CancellationToken, Task<LlamaServerProfilingVramSnapshot>>? captureVramBeforeSpawn,
        LlamaServerBenchmarkLaunchPolicy? benchmarkPolicy,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(resolveArgs);
        ArgumentNullException.ThrowIfNull(body);
        _runtimeMutationGate.BeginOperation();
        try
        {
            // EXCLUSIVE: a profiling spawn must be the only model loading on the host for its measurement to mean
            // anything, so it excludes every ensure for its whole eviction + spawn window.
            await _runtimeMutationGate.EnterExclusiveAsync(ct).ConfigureAwait(false);
            var runtimeGateHeld = true;
            try
            {
                var key = new ProcessKey(modelName, role);

                // Take the SAME single-flight gate the normal ensure path uses, so a concurrent user EnsureRunningAsync for this
                // key queues behind the exclusive profiling spawn instead of racing it.
                var gate = _ensureGates.GetOrAdd(key, static _ => new SemaphoreSlim(initialCount: 1, maxCount: 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // A sibling-role ensure may have registered a detached spawn before this operation took the runtime-mutation gate, and no NEW ensure can register
                    // while it is held: await every same-model spawn already in flight. A failed one leaves nothing to evict; caller cancellation still aborts.
                    var siblingSpawns = _inflightSpawns
                                        .Where(pair => string.Equals(pair.Key.ModelName, modelName, StringComparison.OrdinalIgnoreCase))
                                        .Select(static pair => pair.Value.Task)
                                        .ToArray();
                    foreach (var siblingSpawn in siblingSpawns)
                    {
                        try
                        {
                            await siblingSpawn.WaitAsync(ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception)
                        {
                            // The detached spawn faulted or was cancelled independently; its own cleanup removes the entry.
                        }
                    }

                    // Explicitly evict every warm role for this model before capturing ambient VRAM: admission only auto-evicts an IDLE LRU victim, so a freshly-used
                    // sibling would survive and contaminate the baseline. The gate held here blocks repopulation; a role serving inference refuses and skips the run.
                    if (await EvictAllRolesForProfilingOrRefusalAsync(modelName).ConfigureAwait(false) is { } refusal)
                    {
                        throw new LlamaServerProfilingRefusedException(modelName, refusal.Role, refusal.ActiveLeases, refusal.Reason);
                    }

                    var preSpawnVram = captureVramBeforeSpawn is null
                        ? null
                        : await captureVramBeforeSpawn(ct).ConfigureAwait(false);

                    // Thread-safe per-line sink backing the StartupCapture callback (both server pipes Enqueue concurrently).
                    var startupOutput = new ConcurrentQueue<string>();
                    var fitParamsOutput = new ConcurrentQueue<string>();

                    // Replay profiling uses the supplied frozen args verbatim; explore profiling bypasses only the profile resolver and applies the same launch policy
                    // as normal serving, so helper and server placement evidence is production-equivalent rather than derived from unset llama.cpp defaults.
                    IProcessLaunchTicket? profilingTicket = null;
                    try
                    {
                        if (!_launchAdmissions.TryBeginLaunch(modelName, role, out var profilingAdmission, out profilingTicket)
                            || profilingAdmission is not null)
                        {
                            throw AdmissionRefused("The profiling launch conflicts with another in-flight admission.");
                        }

                        using var ownedProfilingTicket = profilingTicket;
                        profilingTicket = null;
                        var running = await SpawnCoreAsync(key,
                                resolveArgs,
                                startupOutput.Enqueue,
                                fitParamsOutput.Enqueue,
                                ensureMetrics: enableMetrics,
                                applyLaunchPolicy,
                                admission: null,
                                ct,
                                benchmarkPolicy,
                                profilingOwned: true)
                            .ConfigureAwait(false);

                        // The profiling process is registered, so mutation attempts now observe it and return null. Release
                        // the ordering gate while retaining the separate operation barrier through body cleanup.
                        _runtimeMutationGate.ExitExclusive();
                        runtimeGateHeld = false;

                        // Pin against idle eviction for the whole benchmark — the process is never marked-used during the body,
                        // so without the pin the reaper would treat it as idle past the TTL and tear it down mid-measurement.
                        running.Pin();
                        try
                        {
                            var context = new LlamaServerProfilingContext(running.Endpoint,
                                startupOutput.ToArray(),
                                fitParamsOutput.ToArray(),
                                running.Handle.ProcessId)
                            {
                                PreSpawnVram = preSpawnVram,
                                SuccessfulLaunchArguments = running.SuccessfulLaunchArguments,
                                LoadObservation = running.LoadObservation,
                                LaunchReceipt = running.LaunchReceipt
                            };

                            // Mark THIS flow as the owner of the pinned process for the body's duration, so the body's own re-entrant ensure and runtime-info reads
                            // are answered from it instead of deadlocking on the gate this frame holds. The prior value is RESTORED so a nested operation unwinds.
                            var priorScope = _exclusiveProfiling.Value;
                            var scope = new ExclusiveProfilingScope(key, running);
                            _exclusiveProfiling.Value = scope;
                            try
                            {
                                return await body(context, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                scope.Deactivate();
                                _exclusiveProfiling.Value = priorScope;
                            }
                        }
                        finally
                        {
                            // Always unpin + evict the transient profiling process, even on body throw or cancellation.
                            running.Unpin();
                            await _reaper.RemoveProcessAsync(key, running).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        profilingTicket?.Dispose();
                    }
                }
                finally
                {
                    gate.Release();
                }
            }
            finally
            {
                if (runtimeGateHeld)
                {
                    _runtimeMutationGate.ExitExclusive();
                }
            }
        }
        finally
        {
            _runtimeMutationGate.EndOperation();
        }
    }

    /// <summary>Builds a sanitized failure flagged as a deterministic (non-retryable) policy/config outcome.</summary>
    internal static LlamaRuntimeException NonRetryable(string sanitizedMessage)
    {
        var ex = new LlamaRuntimeException(sanitizedMessage);
        ex.Data[NonRetryableMarker] = true;
        return ex;
    }

    /// <summary>A non-retryable launch refusal typed so a caller can tell another in-flight admission from a real failure.</summary>
    private static LlamaLaunchAdmissionRefusedException AdmissionRefused(string sanitizedMessage)
    {
        var ex = new LlamaLaunchAdmissionRefusedException(sanitizedMessage);
        ex.Data[NonRetryableMarker] = true;
        return ex;
    }

    private static LlamaRuntimeException CapabilityIncompatible(string sanitizedMessage, bool canTrySafeFallback)
    {
        var exception = NonRetryable(sanitizedMessage);
        exception.Data[CapabilityIncompatibleMarker] = true;
        if (canTrySafeFallback)
        {
            exception.Data[CapabilitySafeFallbackMarker] = true;
        }

        return exception;
    }

    /// <summary>
    ///     Builds a sanitized readiness-TIMEOUT failure (process alive but slow to load). Flagged so the restart loop
    ///     retries it at most <see cref="LlamaServerSupervisorOptions.MaxReadinessTimeoutRetries" /> times rather than
    ///     the full restart cap.
    /// </summary>
    private static LlamaRuntimeException ReadinessTimedOut(string sanitizedMessage)
    {
        var ex = new LlamaRuntimeException(sanitizedMessage);
        ex.Data[ReadinessTimeoutMarker] = true;
        return ex;
    }

    /// <summary>Reads a model file's on-disk size, returning 0 when the path is missing/unreadable (→ base readiness timeout).</summary>
    private static long TryGetFileSizeBytes(string modelFilePath)
    {
        try
        {
            var info = new FileInfo(modelFilePath);
            return info.Exists ? info.Length : 0L;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return 0L;
        }
    }

    /// <summary>Identifies a process by the model it serves and the role (chat vs embedding).</summary>
    /// <remarks>
    ///     Case-folded, like every other model lookup in the node: the GGUF registry never holds two model names equal
    ///     ignoring case, so a folded key names one model.
    /// </remarks>
    internal readonly record struct ProcessKey(string ModelName, ModelRole Role)
    {
        public bool Equals(ProcessKey other)
        {
            return Role == other.Role && string.Equals(ModelName, other.ModelName, StringComparison.OrdinalIgnoreCase);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(ModelName), Role);
        }
    }

    /// <summary>
    ///     A reference-counted inference lease over a <see cref="RunningProcess" />; disposal releases it exactly once.
    /// </summary>
    /// <remarks>
    ///     <see cref="WasEjected" /> mirrors the underlying process, so an in-flight request that fails right after a
    ///     force-eject classifies the drop as an operator eject rather than a generic provider failure.
    /// </remarks>
    private sealed class InferenceLease : ILlamaServerInferenceLease
    {
        private readonly RunningProcess _process;
        private readonly TimeProvider _timeProvider;
        private readonly IRuntimeResidencyChangeNotifier _residencyNotifier;
        private int _disposed;

        public InferenceLease(RunningProcess process, TimeProvider timeProvider, IRuntimeResidencyChangeNotifier residencyNotifier)
        {
            _process = process;
            _timeProvider = timeProvider;
            _residencyNotifier = residencyNotifier;
        }

        public bool WasEjected => _process.WasEjected;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, value: 1) == 0)
            {
                // Idle time runs from the END of the last use. Stamped before the release so the reaper never sees an unleased process with the stale start-of-request stamp.
                _process.StampLastUsed(_timeProvider.GetUtcNow());
                _process.ReleaseLease();
                _residencyNotifier.NotifyChanged();
            }
        }
    }

    /// <summary>A live, registered process and its last-used timestamp (drives idle-TTL + LRU eviction).</summary>
    internal sealed class RunningProcess
    {
        // Process-wide source of eviction claim ids: always positive, negated by the claimant when it is profiling.
        // Only ever compared for equality, so wraparound is not a real concern; 0 means "no teardown owns this".
        private static long s_nextEvictionClaim;

        private readonly ProcessLiveness _liveness;
        private int _profilingPinned;
        private int _activeLeases;

        // WHICH teardown owns this process, not merely THAT one does: two claimants hold the mark in sequence, so an unconditional rollback would erase the other's.
        // The SIGN is the origin — negative: profiling pre-spawn eviction, positive: operator eject or cap reap — in ONE field, so a read never shows a live eject as a benchmark spawn.
        private long _evictionOwner;
        private int _ejected;
        private int _transient;
        private int _awaitingFirstLease;

        public RunningProcess(IProcessTreeHandle handle, LlamaServerEndpoint endpoint, int port, DateTimeOffset startedUtc)
        {
            _liveness = new ProcessLiveness(startedUtc);
            ReadyUtc = startedUtc;
            Handle = handle;
            Endpoint = endpoint;
            Port = port;
        }

        public IProcessTreeHandle Handle { get; }

        public LlamaServerEndpoint Endpoint { get; }

        public int Port { get; }

        /// <summary>
        ///     The effective per-slot context window (<c>/props default_generation_settings.n_ctx</c>) the server
        ///     actually loaded, captured once after readiness. <see langword="null" /> when <c>/props</c> was unavailable.
        /// </summary>
        public int? EffectiveContextTokens { get; init; }

        /// <summary>Whether the launched argv pins Mixture-of-Experts weights to system RAM.</summary>
        public bool ExpertsOffloaded { get; init; }

        /// <summary>Immutable snapshot of the exact argv for the candidate that reached readiness.</summary>
        public IReadOnlyList<string> SuccessfulLaunchArguments { get; init; } = [];

        /// <summary>Content-free load/readiness observation for operator profiling correlation.</summary>
        public LlamaServerLoadObservation? LoadObservation { get; init; }

        /// <summary>What this spawn actually launched. Benchmark spawns only; null for every other spawn.</summary>
        public LlamaServerLaunchReceipt? LaunchReceipt { get; init; }

        /// <summary>
        ///     <see langword="true" /> for the transient process an exclusive profiling run spawned for its own
        ///     measurement.
        /// </summary>
        /// <remarks>
        ///     Set as part of registration, so it holds from the first instant the process is visible in
        ///     <see cref="LlamaServerProcessSupervisor._processes" /> until profiling's teardown removes it: normal
        ///     inference never reuses it and is never killed by that teardown. Deliberately independent of
        ///     <see cref="IsProfilingPinned" />, which is set only after registration and cleared before removal. A
        ///     refused chat parks on the per-key gate holding only the SHARED mutation gate, so the bounded, cancellable wait cannot invert against the exclusive gate.
        /// </remarks>
        public bool IsProfilingOwned { get; init; }

        public DateTimeOffset LastUsedUtc => _liveness.LastUsedUtc;

        /// <summary>When the process was registered, i.e. became ready.</summary>
        public DateTimeOffset ReadyUtc { get; }

        /// <summary>
        ///     <see langword="true" /> while this process was spawned by a transient request and has had no interactive
        ///     touch since: the reaper applies the short transient idle lifetime and cap admission may evict it in-window.
        /// </summary>
        /// <remarks>Set only at registration, never on a process that already exists; any interactive touch clears it for good.</remarks>
        public bool IsTransient
        {
            get => Volatile.Read(ref _transient) != 0;
            init => _transient = value ? 1 : 0;
        }

        /// <summary>
        ///     <see langword="true" /> from registration until the first inference lease is granted; memory eviction spares such a
        ///     process for <see cref="LlamaServerIdleReaper.FirstLeaseGracePeriod" />, so the request that spawned it can lease it.
        /// </summary>
        /// <remarks>Cleared only AFTER the first lease is counted, so a scan that reads it cleared also sees that lease or its later release.</remarks>
        public bool AwaitingFirstLease
        {
            get => Volatile.Read(ref _awaitingFirstLease) != 0;
            init => _awaitingFirstLease = value ? 1 : 0;
        }

        /// <summary>
        ///     <see langword="true" /> while an operator profiling benchmark owns this process; the idle reaper and the
        ///     cap-admission LRU eviction skip a pinned, non-exited process so it is never torn down mid-measurement.
        /// </summary>
        public bool IsProfilingPinned => Volatile.Read(ref _profilingPinned) != 0;

        /// <summary>Number of in-flight inference requests currently leasing this process (drives graceful-eject drain).</summary>
        public int ActiveLeases => Volatile.Read(ref _activeLeases);

        /// <summary><see langword="true" /> once a teardown has begun for this process — new leases are refused.</summary>
        public bool IsEvicting => EvictionOwner != 0;

        /// <summary>
        ///     The claim currently owning this process's teardown: 0 when none, negative when taken by a profiling
        ///     pre-spawn eviction, positive otherwise.
        /// </summary>
        /// <remarks>
        ///     One read answers both "is a teardown running" and "whose", which is what lets a refusal be classified
        ///     atomically.
        /// </remarks>
        public long EvictionOwner => Volatile.Read(ref _evictionOwner);

        /// <summary><see langword="true" /> once this process was force-ejected while in-flight work still held a lease.</summary>
        public bool WasEjected => Volatile.Read(ref _ejected) != 0;

        /// <summary>Records that a lease was granted, ending <see cref="AwaitingFirstLease" />.</summary>
        public void MarkFirstLeaseGranted()
        {
            Volatile.Write(ref _awaitingFirstLease, value: 0);
        }

        /// <summary>Registers an in-flight inference request against this process.</summary>
        public void AcquireLease()
        {
            Interlocked.Increment(ref _activeLeases);
        }

        /// <summary>Releases a previously-acquired inference lease.</summary>
        public void ReleaseLease()
        {
            Interlocked.Decrement(ref _activeLeases);
        }

        /// <summary>
        ///     Marks the process evicting so new leases are refused while an eject drains the in-flight ones, and
        ///     returns the claim that now owns the mark.
        /// </summary>
        /// <remarks>
        ///     Unconditional, unlike <see cref="TryBeginEvict(bool, out long)" />: an operator eject proceeds even over
        ///     a claim someone else holds, and taking OWNERSHIP is what stops that other claimant's rollback from
        ///     clearing the mark this eject is draining behind.
        /// </remarks>
        public long MarkEvicting()
        {
            var claim = NextEvictionClaim(forProfiling: false);
            Interlocked.Exchange(ref _evictionOwner, claim);
            return claim;
        }

        /// <summary>
        ///     Atomically claims this process as a cap-admission eviction victim.
        /// </summary>
        /// <remarks>
        ///     Sets the evicting mark (so <see cref="LlamaServerProcessSupervisor.TryAcquireInferenceLease(string, ModelRole)" />'s
        ///     post-acquire re-check refuses any racing lease), then re-checks that no lease slipped in first. Returns
        ///     <see langword="false" />, releasing the claim, when a lease won the race, so a process is never torn down
        ///     under in-flight inference. <paramref name="claim" /> is the token to pass to
        ///     <see cref="ReleaseEvictionClaim" />, and is 0 on any failure.
        /// </remarks>
        public bool TryBeginEvict(bool forProfiling, out long claim) =>
            TryBeginEvict(forProfiling, out claim, out _);

        /// <summary>
        ///     As <see cref="TryBeginEvict(bool, out long)" />, additionally reporting WHICH failure occurred.
        /// </summary>
        /// <remarks>
        ///     <paramref name="alreadyEvicting" /> is <see langword="true" /> when another teardown already owned this
        ///     process (the compare-exchange lost) and <see langword="false" /> when an in-flight lease won the race. A
        ///     caller that reports the refusal needs the distinction — the lost-exchange case has no lease count.
        /// </remarks>
        public bool TryBeginEvict(bool forProfiling, out long claim, out bool alreadyEvicting)
        {
            alreadyEvicting = false;
            claim = NextEvictionClaim(forProfiling);
            if (Interlocked.CompareExchange(ref _evictionOwner, claim, comparand: 0) != 0)
            {
                claim = 0;
                alreadyEvicting = true;
                return false; // A teardown already owns this process.
            }

            if (ActiveLeases > 0)
            {
                ReleaseEvictionClaim(claim);
                claim = 0;
                return false;
            }

            return true;
        }

        /// <summary>
        ///     Clears the evicting mark, but ONLY while <paramref name="claim" /> still owns it — a graceful eject that
        ///     timed out, or a profiling pre-spawn eviction rolling its claims back.
        /// </summary>
        /// <remarks>
        ///     A claim another teardown has since taken over is left alone: clearing it would re-open leasing on a
        ///     process that eject is between its drain check and its teardown of, and the new request would then be
        ///     killed by that teardown.
        /// </remarks>
        public void ReleaseEvictionClaim(long claim)
        {
            if (claim != 0)
            {
                _ = Interlocked.CompareExchange(ref _evictionOwner, value: 0, claim);
            }
        }

        /// <summary>A fresh claim, negated when the claimant is a profiling pre-spawn eviction — see <see cref="EvictionOwner" />.</summary>
        private static long NextEvictionClaim(bool forProfiling)
        {
            var claim = Interlocked.Increment(ref s_nextEvictionClaim);
            return forProfiling ? -claim : claim;
        }

        /// <summary>Records a force-eject with in-flight work so the leaseholder classifies the drop as an operator eject.</summary>
        public void MarkEjected()
        {
            Interlocked.Exchange(ref _ejected, value: 1);
        }

        public void MarkUsed(DateTimeOffset now, ModelResidencyIntent intent = ModelResidencyIntent.Interactive)
        {
            StampLastUsed(now);
            if (intent != ModelResidencyIntent.Transient)
            {
                ClearTransient();
            }
        }

        /// <summary>Refreshes the idle clock only; unlike <see cref="MarkUsed" /> it never touches the transient mark.</summary>
        public void StampLastUsed(DateTimeOffset now) =>
            _liveness.MarkUsed(now);

        public void ClearTransient()
        {
            Volatile.Write(ref _transient, value: 0);
        }

        public bool TryClaimLivenessProbe(DateTimeOffset now, TimeSpan interval) =>
            _liveness.TryClaimLivenessProbe(now, interval);

        public void ResetLivenessFailures() =>
            _liveness.ResetLivenessFailures();

        public int RecordLivenessFailure() =>
            _liveness.RecordLivenessFailure();

        /// <summary>Reserves this process for a profiling benchmark, exempting it from idle eviction.</summary>
        public void Pin()
        {
            Interlocked.Exchange(ref _profilingPinned, value: 1);
        }

        /// <summary>Releases the profiling reservation so normal idle eviction resumes.</summary>
        public void Unpin()
        {
            Interlocked.Exchange(ref _profilingPinned, value: 0);
        }
    }
}
