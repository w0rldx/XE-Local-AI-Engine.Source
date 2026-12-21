namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using System.Net.Sockets;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using static VllmActionRefusal;

/// <summary>
///     Owns the node's one managed vLLM server (ADR 0025 §6): leases, the start sequence, the idle stop, the operator Stop,
///     and its place on the GPU as a device tenant of <see cref="GpuIdleHolderBroker" />.
/// </summary>
/// <remarks>
///     One lock, never held across an await or I/O, guards every phase change. Start order: a preflight (use lock, model lock, start
///     request and its key) before any drain, then shared gate hold, tenant registration, load ticket, fit check and reservation, spawn;
///     ticket and reservation go at ready, the rest at a verified stop. The start is detached from callers' tokens and cancelled only when no lease waits. Each generation is its own
///     tenant, which never latches demand. A different model is refused at once while the server is starting or leased.
/// </remarks>
public sealed partial class VllmServerCoordinator : IVllmModelServingStopper, IAsyncDisposable
{
    /// <summary>How long a server with no lease stays up.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(15);

    private readonly GpuIdleHolderBroker _broker;
    private readonly IGpuWorkGate _gate;
    private readonly IGpuModelLoadAdmission _loadAdmission;
    private readonly ILogger<VllmServerCoordinator> _logger;
    private readonly Func<VllmModelStore> _models;
    private readonly IVllmRuntimeService _runtime;
    private readonly IServiceScopeFactory _scopes;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly IVllmServerSupervisor _supervisor;
    private readonly Lock _sync = new();
    private readonly TimeProvider _time;
    private Server? _current;
    private bool _disposed;
    private long _lastGeneration;

    // Bumped by every operator Stop that acts: a caller that entered before it never starts a replacement.
    private long _stops;

    // The one start preflight in flight; a caller that would prepare another waits for it to end, and a forced Stop cancels it.
    private Preflight? _preparing;
    private string? _lastFailure;
    private string? _lastFailureTail;

    /// <param name="models">The model store, resolved on first use: the store's delete calls back into this coordinator.</param>
    /// <param name="scopes">Resolves the scoped capacity service once per start.</param>
    public VllmServerCoordinator(IVllmServerSupervisor supervisor,
        IVllmRuntimeService runtime,
        Func<VllmModelStore> models,
        IGpuWorkGate gate,
        GpuIdleHolderBroker broker,
        IGpuModelLoadAdmission loadAdmission,
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger<VllmServerCoordinator> logger)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(loadAdmission);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _supervisor = supervisor;
        _runtime = runtime;
        _models = models;
        _gate = gate;
        _broker = broker;
        _loadAdmission = loadAdmission;
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    /// <summary>The idle stop's delay; <see cref="DefaultIdleTimeout" /> outside tests.</summary>
    internal TimeSpan IdleTimeout { get; init; } = DefaultIdleTimeout;

    /// <summary>Test seam: runs after the last waiter left a start and before that start is cancelled, outside the lock.</summary>
    internal Action? BeforeAbandonedStartCancel { get; init; }

    /// <summary>Test seam: runs with what a caller chose to wait out (a drain, a winding-down start, another caller's preflight) before its own wait.</summary>
    internal Func<Task, Task>? BeforeSettlingWait { get; init; }

    /// <summary>Test seam: runs after a waiter saw its generation become ready and before it takes the lock for its lease.</summary>
    internal Func<Task>? BeforeReadyGrant { get; init; }

    /// <summary>The ready generation, or <see langword="null" /> when no server answers.</summary>
    public long? CurrentGeneration
    {
        get
        {
            lock (_sync)
            {
                return _current is { Phase: VllmServerPhase.Ready } server ? server.Generation : null;
            }
        }
    }

    /// <summary>A snapshot for the status route; a cold start's preflight shows as its model Starting, held by its caller.</summary>
    public VllmServerState State
    {
        get
        {
            lock (_sync)
            {
                if (_current is null && _preparing is { Stopped: false } preflight)
                {
                    return new VllmServerState
                    {
                        Phase = VllmServerPhase.Starting,
                        ModelId = preflight.ModelId,
                        Leases = 1,
                        StartedAtUtc = preflight.StartedAtUtc,
                        LastFailure = _lastFailure,
                        LastFailureTail = _lastFailureTail
                    };
                }

                return new VllmServerState
                {
                    Phase = _current?.Phase ?? VllmServerPhase.Stopped,
                    ModelId = _current?.ModelId,
                    Generation = _current?.Generation,
                    Leases = _current?.Leases ?? 0,
                    StartedAtUtc = _current?.StartedAtUtc,
                    LastFailure = _lastFailure,
                    LastFailureTail = _lastFailureTail
                };
            }
        }
    }

    /// <summary>
    ///     A serving lease on a ready server for <paramref name="modelId" />: joins the one serving or starting it, waits out an idle
    ///     server on another model, or starts one. Granted only on a generation whose launch key is the model's stored passed verification.
    /// </summary>
    /// <remarks>
    ///     The key is compared under the lock: on the ready fast path, before a start begins, and for every waiter at ready. A start is
    ///     prepared (<see cref="PrepareStartAsync" />) before any drain, so a refusal of the model's own never stops another model's server.
    /// </remarks>
    /// <exception cref="ManagedModelBusyException">The server starts or serves another model for a lease holder.</exception>
    /// <exception cref="VllmServerStartException">The start failed or was refused, or the launch is not verified; the message is user-safe.</exception>
    public Task<VllmServerLease> AcquireAsync(string modelId, CancellationToken ct) =>
        AcquireCoreAsync(modelId, serving: true, ct);

    /// <summary>The load test's lease: as <see cref="AcquireAsync" />, on a launch not verified yet; it records <see cref="VllmServerLease.LaunchKey" />.</summary>
    public Task<VllmServerLease> AcquireForVerificationAsync(string modelId, CancellationToken ct) =>
        AcquireCoreAsync(modelId, serving: false, ct);

    private async Task<VllmServerLease> AcquireCoreAsync(string modelId, bool serving, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        // Resolved outside the lock: the first resolution may construct the store.
        var models = _models();
        VllmPreparedStart? prepared = null;
        Preflight? preparing = null;
        long? stops = null;
        try
        {
            while (true)
            {
                // Read the shared selection outside _sync. The stored proof is checked again inside it.
                var currentKey = models.CurrentLaunchKeyOrNull(modelId);
                var blocked = currentKey is null ? _runtime.GetStatus().BlockedReason : null;
                Server? server = null;
                Task? settling = null;
                long? reserved = null;
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);

                    // An operator Stop since this caller entered ended what it prepared or waited for: no start may follow it.
                    stops ??= _stops;
                    if (stops != _stops)
                    {
                        throw StoppedBeforeReady();
                    }

                    if (blocked is not null)
                    {
                        if (_current is { Phase: VllmServerPhase.Ready, Leases: 0 } idle)
                        {
                            _ = BeginDrain(idle, "the shared runtime policy blocks this environment");
                        }

                        else if (_current is { } leased)
                        {
                            leased.PolicyBlocked = true;
                        }

                        throw Refusal(blocked);
                    }

                    var needsStart = _current is null || (_current is { Phase: VllmServerPhase.Ready, Leases: 0 } && !SameModel(_current, modelId));
                    if (needsStart && prepared is null)
                    {
                        // In memory: a model with no stored pass is refused before anything is prepared, drained or started.
                        if (serving && models.VerifiedLaunchKeyOrNull(modelId) is null)
                        {
                            throw NotVerified(models, serving);
                        }

                        // One preflight at a time, so a concurrent caller of the same model joins the start it prepares.
                        if (_preparing is { } other)
                        {
                            settling = other.Done.Task;
                        }
                        else
                        {
                            _preparing = preparing = new Preflight(modelId, _time.GetUtcNow());
                            reserved = ++_lastGeneration;
                        }
                    }
                    else if (needsStart && _current is null)
                    {
                        if (!MayGrant(prepared!.Launch.LaunchKey, currentKey, serving, models, modelId))
                        {
                            throw NotVerified(models, serving);
                        }

                        _current = server = BeginStart(modelId, prepared);
                    }
                    else if (needsStart)
                    {
                        settling = BeginDrain(_current!, "a turn asked for " + modelId);
                    }
                    else
                    {
                        server = _current!;
                        switch (server.Phase)
                        {
                            case VllmServerPhase.Ready when SameModel(server, modelId):
                                if (!MayGrant(server.Launch.LaunchKey, currentKey, serving, models, server.ModelId))
                                {
                                    throw NotVerified(models, serving);
                                }

                                server.Leases++;
                                DisarmIdleTimer(server);
                                return Lease(server);
                            case VllmServerPhase.Starting when SameModel(server, modelId) && server.WindingDown:
                                // Nobody waited for this start any more and it is winding down: let it end, then start afresh.
                                settling = server.Ready.Task;
                                server = null;
                                break;
                            case VllmServerPhase.Starting when SameModel(server, modelId):
                                // No pass can be recorded for a key while it starts, so a refusal now is the refusal at ready.
                                if (!MayGrant(server.Launch.LaunchKey, currentKey, serving, models, server.ModelId))
                                {
                                    throw NotVerified(models, serving);
                                }

                                server.Leases++;
                                break;
                            case VllmServerPhase.Starting:
                            case VllmServerPhase.Ready:
                                throw new ManagedModelBusyException();
                            case VllmServerPhase.Draining:
                                settling = server.Drain;
                                server = null;
                                break;
                            default:
                                throw new VllmServerStartException("The previous vLLM process is not confirmed gone. Stop it in Node Settings, then try again.")
                                {
                                    Failure = VllmServerStartFailure.AlreadyRunning
                                };
                        }
                    }
                }

                if (reserved is { } generation)
                {
                    prepared = await PrepareStartAsync(models, modelId, generation, serving, preparing!, ct);
                    continue;
                }

                // A drain, a winding-down start or another caller's preflight: wait it out, then decide afresh.
                if (settling is not null)
                {
                    if (BeforeSettlingWait is { } beforeWait)
                    {
                        await beforeWait(settling);
                    }

                    try
                    {
                        await settling.WaitAsync(ct);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or VllmServerStartException && !ct.IsCancellationRequested)
                    {
                        // That start's own outcome; this caller starts its own.
                    }

                    continue;
                }

                // Begun or joined: the start owns the use lock, the model lock goes, and the next preflight may run.
                prepared?.Dispose();
                prepared = null;
                EndPreparing(preparing);
                preparing = null;
                return await AwaitReadyAsync(server!, serving, models, ct);
            }
        }
        finally
        {
            prepared?.Dispose();
            EndPreparing(preparing);
        }
    }

    /// <summary>Waits for <paramref name="server" /> to answer, then grants the waiter's counted lease if the generation may serve it.</summary>
    private async Task<VllmServerLease> AwaitReadyAsync(Server server, bool serving, VllmModelStore models, CancellationToken ct)
    {
        try
        {
            await server.Ready.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ReleaseAsync(server);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new VllmServerStartException("The vLLM server was stopped before it became ready.", exception)
            {
                Failure = VllmServerStartFailure.Refused
            };
        }

        if (BeforeReadyGrant is { } beforeGrant)
        {
            await beforeGrant();
        }

        var currentKey = models.CurrentLaunchKeyOrNull(server.ModelId);
        var blocked = currentKey is null && _runtime.GetStatus().BlockedReason is not null;
        var stopped = false;
        lock (_sync)
        {
            // Ready runs its continuations later: a Stop or an exit may have ended this generation before this waiter got the lock.
            if (!ReferenceEquals(_current, server) || server.Phase != VllmServerPhase.Ready)
            {
                stopped = true;
            }
            else if (MayGrant(server.Launch.LaunchKey, currentKey, serving, models, server.ModelId))
            {
                return Lease(server);
            }

            server.PolicyBlocked |= blocked;
        }

        await ReleaseAsync(server);
        throw stopped ? Refusal("The vLLM server was stopped before this request could use it.") : NotVerified(models, serving);
    }

    // Interlocked, so the write needs no lock; every read of _preparing is under it.
    private void EndPreparing(Preflight? preparing)
    {
        _ = Interlocked.CompareExchange(ref _preparing, null, preparing);
        preparing?.Done.TrySetResult();
        preparing?.Cancellation.Dispose();
    }

    /// <summary>The preflight (<see cref="VllmPreparedStart.PrepareAsync" />) outside the lock, its refusal the card's last failure; then, serving, the key match.</summary>
    private async Task<VllmPreparedStart> PrepareStartAsync(VllmModelStore models, string modelId, long generation, bool serving, Preflight preflight, CancellationToken ct)
    {
        VllmPreparedStart prepared;
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct, preflight.Cancellation.Token);
            prepared = await VllmPreparedStart.PrepareAsync(_runtime, models, modelId, generation, bound.Token);
        }
        catch (OperationCanceledException) when (preflight.Cancellation.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw StoppedBeforeReady();
        }
        catch (VllmServerStartException exception)
        {
            RecordFailure(exception);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Preparing the vLLM start for {ModelId} failed.", modelId);
            var failure = new VllmServerStartException("The vLLM server could not be started.", exception);
            RecordFailure(failure);
            throw failure;
        }

        if (serving && !MayServe(prepared.Launch.LaunchKey, models, modelId))
        {
            prepared.Dispose();
            throw NotVerified(models, serving);
        }

        return prepared;
    }

    private void RecordFailure(VllmServerStartException failure)
    {
        lock (_sync)
        {
            _lastFailure = failure.Message;
            _lastFailureTail = failure.StderrTail;
        }
    }

    /// <summary>A stream to <paramref name="generation" />'s socket; refused unless that generation is the ready one.</summary>
    /// <exception cref="ExternalProviderModelUnavailableException">The generation stopped or was replaced.</exception>
    public async ValueTask<Stream> ConnectAsync(long generation, CancellationToken ct)
    {
        string socketPath;
        string modelId;
        string? launchKey;
        lock (_sync)
        {
            if (_current is not { Phase: VllmServerPhase.Ready, Started: { } started } server || server.Generation != generation)
            {
                throw new ExternalProviderModelUnavailableException("The managed vLLM server for this request is no longer running.");
            }

            socketPath = started.SocketPath;
            modelId = server.ModelId;
            launchKey = server.Launch.LaunchKey;
        }

        if (launchKey is null || launchKey != _models().CurrentLaunchKeyOrNull(modelId))
        {
            throw new ExternalProviderModelUnavailableException("The selected vLLM runtime or model changed. Verify it again.");
        }

        Socket? socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            var stream = new NetworkStream(socket, ownsSocket: true);
            socket = null;
            return stream;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    /// <summary>The tenant's demand: only an idle <paramref name="server" /> stops; a starting or busy one ignores it, since a tenant never latches.</summary>
    private void RequestPreemption(Server server)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_current, server) && server is { Phase: VllmServerPhase.Ready, Leases: 0 })
            {
                _ = BeginDrain(server, "GPU work asked it to yield");
            }
        }
    }

    private bool IsIdle(Server server)
    {
        lock (_sync)
        {
            return ReferenceEquals(_current, server) && server is { Phase: VllmServerPhase.Ready, Leases: 0 };
        }
    }

    /// <summary>
    ///     The tenant's wait: false at once while starting, leased or unconfirmed; true at once once gone; an idle server is
    ///     stopped and its verified stop awaited within <paramref name="bound" />.
    /// </summary>
    private async Task<bool> WaitForReleaseAsync(Server server, TimeSpan bound, CancellationToken ct)
    {
        Task<bool> drained;
        lock (_sync)
        {
            if (!ReferenceEquals(_current, server))
            {
                return true;
            }

            switch (server.Phase)
            {
                case VllmServerPhase.Ready when server.Leases == 0:
                    drained = BeginDrain(server, "other GPU work is waiting for it to yield");
                    break;
                case VllmServerPhase.Draining:
                    drained = server.Drain;
                    break;
                default:
                    return false;
            }
        }

        try
        {
            return await drained.WaitAsync(bound, _time, ct);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Cancels a start in flight and disarms the idle timer; the supervisor's own disposal tree-kills the process.</summary>
    public async ValueTask DisposeAsync()
    {
        Server? server;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            server = _current;
            if (server is not null)
            {
                DisarmIdleTimer(server);
            }
        }

        await _shutdown.CancelAsync();
        if (server is not null)
        {
            try
            {
                await server.Ready.Task;
            }
            catch (Exception exception) when (exception is OperationCanceledException or VllmServerStartException)
            {
                // The start ended with the host; nothing waits for it.
            }
        }

        _shutdown.Dispose();
    }

    private static bool SameModel(Server server, string modelId) =>
        string.Equals(server.ModelId, modelId, StringComparison.Ordinal);

    internal static VllmServerStartException Refusal(string message) =>
        new(message)
        {
            Failure = VllmServerStartFailure.Refused
        };

    internal static VllmServerStartException Busy(string message) =>
        new(message)
        {
            Failure = VllmServerStartFailure.Busy
        };

    private static string Describe(GpuWorkKind? kind) =>
        kind switch
        {
            GpuWorkKind.TrainingRun => "a training run",
            GpuWorkKind.EvaluationRun => "a training evaluation",
            GpuWorkKind.Export => "a model export",
            GpuWorkKind.ModelLabExperiment => "a Model Lab experiment",
            GpuWorkKind.StrataServer => "the managed Strata server",
            GpuWorkKind.ImageJob => "an image generation",
            _ => "other exclusive work"
        };

    /// <summary>The shared holder the gate refuses this server beside, for the refusal text only.</summary>
    private GpuWorkKind? BlockingSharedKind() =>
        _gate.Holders.Contains(GpuWorkKind.ImageJob) ? GpuWorkKind.ImageJob : null;

    private static VllmActionResult Completed() =>
        new()
        {
            Outcome = VllmActionOutcome.Completed
        };

    private static VllmActionResult UnverifiedResult() =>
        Refused(VllmActionOutcome.Failed, "The vLLM process could not be confirmed gone. Stop it again.");

    /// <summary>A new Starting generation of <paramref name="prepared" />'s launch; its detached start task owns the use lock and the holds it takes. Under the lock.</summary>
    private Server BeginStart(string modelId, VllmPreparedStart prepared)
    {
        var server = new Server(this, prepared.Launch.Request.Generation, modelId, _time.GetUtcNow(), CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
        {
            Leases = 1,
            Launch = prepared.Launch,
            Reservation = prepared.Footprint,
            UseLock = prepared.TakeUseLock()
        };
        _ = Task.Run(() => RunStartAsync(server), CancellationToken.None);
        return server;
    }

    /// <summary>The grant check (invariant I1): a launch key that is the model's stored passed verification now. Under the lock.</summary>
    private static bool MayGrant(string? launchKey, string? currentKey, bool serving, VllmModelStore models, string modelId) =>
        launchKey is not null && launchKey == currentKey && (!serving || MayServe(launchKey, models, modelId));

    private static bool MayServe(string? launchKey, VllmModelStore models, string modelId) =>
        launchKey is not null && string.Equals(launchKey, models.VerifiedLaunchKeyOrNull(modelId), StringComparison.Ordinal);

    // An unreadable records file empties the stored passes: its own error names the remedy, not a verify the operator already did.
    private static VllmServerStartException NotVerified(VllmModelStore models, bool serving) =>
        Refusal(models.RecordsErrorOrNull() ?? (serving
            ? "Verify this model on the Models page first."
            : "The model or the vLLM runtime changed while the server started. Verify again."));

    private VllmServerLease Lease(Server server) =>
        new(server.Generation, server.Launch.LaunchKey, () => ReleaseAsync(server));

    private async ValueTask ReleaseAsync(Server server)
    {
        var cancelStart = false;
        lock (_sync)
        {
            if (!ReferenceEquals(_current, server) || server.Leases == 0)
            {
                return;
            }

            server.Leases--;
            if (server.Leases > 0)
            {
                return;
            }

            if (server.Phase == VllmServerPhase.Starting)
            {
                // Marked under the lock at the zero transition: a caller arriving before the cancel lands waits it out instead of joining.
                server.WindingDown = true;
                cancelStart = true;
            }
            else if (server.Phase == VllmServerPhase.Ready)
            {
                if (server.PolicyBlocked)
                {
                    _ = BeginDrain(server, "the shared runtime policy blocks this environment");
                }
                else
                {
                    ArmIdleTimer(server);
                }
            }
        }

        // Nobody waits for the start any more: a queued start releases its holds, a spawning one is killed.
        if (cancelStart)
        {
            BeforeAbandonedStartCancel?.Invoke();
            await CancelStartAsync(server);
        }
    }

    /// <summary>Moves a ready server to Draining and starts its verified stop once, logging why. Under the lock.</summary>
    private Task<bool> BeginDrain(Server server, string reason)
    {
        _logger.LogInformation("Stopping the vLLM server for {ModelId} (generation {Generation}): {Reason}.", server.ModelId, server.Generation, reason);
        server.Phase = VllmServerPhase.Draining;
        DisarmIdleTimer(server);
        server.Drain = Task.Run(() => DrainAsync(server), CancellationToken.None);
        return server.Drain;
    }

    private async Task<bool> DrainAsync(Server server)
    {
        bool verified;
        try
        {
            verified = await _supervisor.StopAsync(server.Generation, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Stopping the vLLM server (generation {Generation}) failed.", server.Generation);
            verified = false;
        }

        return Finish(server, verified);
    }

    /// <summary>A verified stop releases every hold; an unverified one keeps them (<see cref="VllmServerPhase.StopUnverified" />).</summary>
    private bool Finish(Server server, bool verified)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_current, server))
            {
                return true;
            }

            if (!verified)
            {
                server.Phase = VllmServerPhase.StopUnverified;
                _logger.LogError("The vLLM server (generation {Generation}) was not confirmed gone; its GPU hold stays until a Stop verifies it.", server.Generation);
                return false;
            }

            _current = null;
        }

        ReleaseHolds(server);
        return true;
    }

    /// <summary>The supervisor's report of an unrequested exit of a ready generation; a stale generation's report is ignored.</summary>
    private void OnExit(VllmServerExit exit)
    {
        Server server;
        var release = false;
        lock (_sync)
        {
            // Starting too: the supervisor reports ready before this coordinator records it, and the exit may land in between.
            if (_current is not { Phase: VllmServerPhase.Ready or VllmServerPhase.Starting } current || current.Generation != exit.Generation)
            {
                return;
            }

            server = current;

            DisarmIdleTimer(server);
            _lastFailure = exit.ExitCode is { } code
                ? $"The vLLM server exited unexpectedly (exit code {code})."
                : "The vLLM server exited unexpectedly.";
            _lastFailureTail = exit.StderrTail;
            if (exit.Verified)
            {
                _current = null;
                release = true;
            }
            else
            {
                server.Phase = VllmServerPhase.StopUnverified;
            }
        }

        _logger.LogWarning("The vLLM server (generation {Generation}) exited unexpectedly (exit code {ExitCode}, verified {Verified}).",
            exit.Generation, exit.ExitCode, exit.Verified);
        if (release)
        {
            ReleaseHolds(server);
        }
    }

    /// <summary>The start sequence of ADR 0025 §6, detached; completes <see cref="Server.Ready" /> once, either way.</summary>
    private async Task RunStartAsync(Server server)
    {
        var ct = server.StartCancellation.Token;
        IDisposable? ticket = null;
        IDisposable? reservation = null;
        try
        {
            // The tenant is not registered yet, so this retry's wait can stop an idle Model Lab worker and never waits on this server.
            server.GateHold = await _gate.BeginSharedOrNullAsync(_broker, GpuWorkKind.VllmServer, ct)
                              ?? throw Busy($"The GPU is busy with {Describe(_gate.ExclusiveKind ?? BlockingSharedKind())}. Try again when it finishes.");
            _broker.RegisterTenant(server);
            server.TenantRegistered = true;

            ticket = await _loadAdmission.AcquireAsync(ct);

            // Fresh after the ticket: a load that finished while this start queued is in the live free figure, and nothing of ours is booked yet.
            await using (var scope = _scopes.CreateAsyncScope())
            {
                var fit = await scope.ServiceProvider.GetRequiredService<ICapacityService>().TryReserveFixedFootprintAsync(server.Reservation, ct);
                reservation = fit.Reservation ?? throw Busy(fit.Refusal ?? "The vLLM server does not fit in the free GPU memory.");
            }

            var started = await _supervisor.StartAsync(server.Launch.Request, OnExit, ct);

            // Ready: live free VRAM nets the server out from here, so neither the ticket nor the booking is needed any more.
            reservation.Dispose();
            ticket.Dispose();
            var exitedFirst = false;
            var stoppedFirst = false;
            lock (_sync)
            {
                if (ReferenceEquals(_current, server) && server is { Phase: VllmServerPhase.Starting, WindingDown: true })
                {
                    // A Stop or the last waiter's departure decided to end this start while the process came up: never publish it.
                    server.Started = started;
                    _ = BeginDrain(server, "it was stopped while it became ready");
                    stoppedFirst = true;
                }
                else if (ReferenceEquals(_current, server) && server.Phase == VllmServerPhase.Starting)
                {
                    server.Started = started;
                    server.Phase = VllmServerPhase.Ready;
                    _lastFailure = null;
                    _lastFailureTail = null;
                    if (server.Leases == 0)
                    {
                        ArmIdleTimer(server);
                    }
                }
                else
                {
                    exitedFirst = true;
                }
            }

            if (stoppedFirst)
            {
                server.Ready.TrySetException(StoppedBeforeReady());
                _ = server.Ready.Task.Exception;
                return;
            }

            if (exitedFirst)
            {
                server.Ready.TrySetException(new VllmServerStartException("The vLLM server exited right after it became ready."));
                _ = server.Ready.Task.Exception;
                return;
            }

            _logger.LogInformation("The vLLM server for {ModelId} is ready (generation {Generation}, pid {ProcessId}).",
                server.ModelId, server.Generation, started.ProcessId);
            server.Ready.TrySetResult();
        }
        catch (Exception exception)
        {
            reservation?.Dispose();
            ticket?.Dispose();
            FailStart(server, exception);
        }
        finally
        {
            server.StartCancellation.Dispose();
        }
    }

    private void FailStart(Server server, Exception exception)
    {
        var unverified = exception is VllmServerStartException { Verified: false };
        var failure = exception switch
        {
            VllmServerStartException start => start,
            OperationCanceledException => null,
            GpuModelLoadAdmissionTimeoutException timeout => new VllmServerStartException("Another model load held the GPU too long. Try again.", timeout)
            {
                Failure = VllmServerStartFailure.Busy
            },
            _ => new VllmServerStartException("The vLLM server could not be started.", exception)
        };
        if (failure is not null && exception is not VllmServerStartException)
        {
            _logger.LogWarning(exception, "Starting the vLLM server for {ModelId} failed.", server.ModelId);
        }

        var release = false;
        lock (_sync)
        {
            if (failure is not null)
            {
                _lastFailure = failure.Message;
                _lastFailureTail = failure.StderrTail;
            }

            if (ReferenceEquals(_current, server))
            {
                if (unverified)
                {
                    server.Phase = VllmServerPhase.StopUnverified;
                }
                else
                {
                    _current = null;
                    release = true;
                }
            }
        }

        if (release)
        {
            ReleaseHolds(server);
        }

        if (failure is null)
        {
            server.Ready.TrySetCanceled(server.StartCancellation.Token);
        }
        else
        {
            server.Ready.TrySetException(failure);
            _ = server.Ready.Task.Exception;
        }
    }

    /// <summary>Gives back the registration, the gate hold and the use lock, in that order, once. Never under the lock.</summary>
    private void ReleaseHolds(Server server)
    {
        if (!server.TryMarkHoldsReleased())
        {
            return;
        }

        if (server.TenantRegistered)
        {
            _broker.DeregisterTenant(server);
        }

        server.GateHold?.Dispose();
        server.UseLock?.Dispose();
    }

    /// <summary>One server generation, the device tenant it registers as, and what it holds. Mutable state is read and written under the coordinator's lock.</summary>
    private sealed class Server : IGpuIdleHolder
    {
        private readonly VllmServerCoordinator _owner;
        private int _holdsReleased;

        public Server(VllmServerCoordinator owner, long generation, string modelId, DateTimeOffset startedAtUtc, CancellationTokenSource startCancellation)
        {
            _owner = owner;
            Generation = generation;
            ModelId = modelId;
            StartedAtUtc = startedAtUtc;
            StartCancellation = startCancellation;
        }

        public long Generation { get; }

        public string ModelId { get; }

        public DateTimeOffset StartedAtUtc { get; }

        public CancellationTokenSource StartCancellation { get; }

        /// <summary>Completes when the start reaches ready; faults with the start's failure, cancels when nobody waited.</summary>
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public VllmServerPhase Phase { get; set; } = VllmServerPhase.Starting;

        public int Leases { get; set; }

        public Task<bool> Drain { get; set; } = Task.FromResult(result: true);

        public ITimer? IdleTimer { get; set; }
        public long IdleSince { get; set; }

        public VllmServerStarted? Started { get; set; }

        /// <summary>The prepared start request and its launch key; a serving lease needs that key to equal the model's stored pass.</summary>
        public required VllmStartLaunch Launch { get; init; }

        public required ResourceFootprint Reservation { get; init; }

        public IDisposable? UseLock { get; set; }

        public IDisposable? GateHold { get; set; }

        public bool TenantRegistered { get; set; }

        /// <summary>Set under the lock once nobody waits for this start or a Stop cancels it: no caller joins it from then on.</summary>
        public bool WindingDown { get; set; }

        public bool PolicyBlocked { get; set; }

        public bool IsIdle => _owner.IsIdle(this);

        public void RequestPreemption() =>
            _owner.RequestPreemption(this);

        public Task<bool> WaitForReleaseAsync(TimeSpan bound, CancellationToken ct) =>
            _owner.WaitForReleaseAsync(this, bound, ct);

        public bool TryMarkHoldsReleased() =>
            Interlocked.Exchange(ref _holdsReleased, 1) == 0;
    }
}
