namespace XE_Local_AI_Engine.Client.Services.Vllm;

using System.Globalization;
using System.Net.Sockets;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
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
///     One lock, never held across an await, guards every phase change. Start order: use lock, shared gate hold, tenant
///     registration, load ticket, fit check and reservation, spawn; ticket and reservation go at ready, the rest at a verified
///     stop. The start is detached from callers' tokens and cancelled only when no lease waits. Each generation is its own
///     tenant, which never latches demand. A different model is refused at once while the server is starting or leased.
/// </remarks>
public sealed class VllmServerCoordinator : IVllmModelServingStopper, IAsyncDisposable
{
    /// <summary>How long a server with no lease stays up.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(15);

    private const long Mib = 1024 * 1024;
    private const long Gib = 1024 * Mib;

    /// <summary>The CUDA context a vLLM process allocates beyond its <c>--gpu-memory-utilization</c> share.</summary>
    private const long CudaContextBytes = Gib;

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

    /// <summary>A snapshot for the status route.</summary>
    public VllmServerState State
    {
        get
        {
            lock (_sync)
            {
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
    ///     A lease on a ready server for <paramref name="modelId" />: joins the one serving or starting it, waits out an idle
    ///     server on another model, or starts one. Returns once the server answers on its socket.
    /// </summary>
    /// <exception cref="ManagedModelBusyException">The server starts or serves another model for a lease holder.</exception>
    /// <exception cref="VllmServerStartException">The start failed or was refused; the message is user-safe.</exception>
    public async Task<VllmServerLease> AcquireAsync(string modelId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        while (true)
        {
            Server server;
            Task? drained = null;
            Task? settling = null;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_current is null)
                {
                    _current = server = BeginStart(modelId);
                }
                else
                {
                    server = _current;
                    switch (server.Phase)
                    {
                        case VllmServerPhase.Ready when SameModel(server, modelId):
                            server.Leases++;
                            DisarmIdleTimer(server);
                            return Lease(server);
                        case VllmServerPhase.Starting when SameModel(server, modelId) && server.WindingDown:
                            // Nobody waited for this start any more and it is winding down: let it end, then start afresh.
                            settling = server.Ready.Task;
                            break;
                        case VllmServerPhase.Starting when SameModel(server, modelId):
                            server.Leases++;
                            break;
                        case VllmServerPhase.Starting:
                        case VllmServerPhase.Ready when server.Leases > 0:
                            throw new ManagedModelBusyException();
                        case VllmServerPhase.Ready:
                            drained = BeginDrain(server, "a turn asked for " + modelId);
                            break;
                        case VllmServerPhase.Draining:
                            drained = server.Drain;
                            break;
                        default:
                            throw new VllmServerStartException("The previous vLLM process is not confirmed gone. Stop it in Node Settings, then try again.")
                            {
                                Failure = VllmServerStartFailure.AlreadyRunning
                            };
                    }
                }
            }

            if (drained is not null)
            {
                await drained.WaitAsync(ct);
                continue;
            }

            if (settling is not null)
            {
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

            return Lease(server);
        }
    }

    /// <summary>A stream to <paramref name="generation" />'s socket; refused unless that generation is the ready one.</summary>
    /// <exception cref="ExternalProviderModelUnavailableException">The generation stopped or was replaced.</exception>
    public async ValueTask<Stream> ConnectAsync(long generation, CancellationToken ct)
    {
        string socketPath;
        lock (_sync)
        {
            if (_current is not { Phase: VllmServerPhase.Ready, Started: { } started } server || server.Generation != generation)
            {
                throw new ExternalProviderModelUnavailableException("The managed vLLM server for this request is no longer running.");
            }

            socketPath = started.SocketPath;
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

    /// <summary>The operator's Stop: refused while a lease is held unless <paramref name="force" />; retries an unverified kill.</summary>
    public async Task<VllmActionResult> StopAsync(bool force, CancellationToken ct)
    {
        Server server;
        VllmServerPhase phase;
        var drained = Task.FromResult(result: false);
        lock (_sync)
        {
            if (_current is null)
            {
                return Completed();
            }

            server = _current;
            phase = server.Phase;
            if (phase is VllmServerPhase.Starting or VllmServerPhase.Ready && server.Leases > 0 && !force)
            {
                return Refused(VllmActionOutcome.Busy, "A turn is using the vLLM server. Wait for it to finish, or force the stop.");
            }

            if (phase == VllmServerPhase.Starting)
            {
                server.WindingDown = true;
                _logger.LogInformation("Cancelling the vLLM start for {ModelId} (generation {Generation}): the operator stopped it.", server.ModelId, server.Generation);
            }
            else if (phase == VllmServerPhase.Ready)
            {
                drained = BeginDrain(server, "the operator stopped it");
            }
            else if (phase == VllmServerPhase.Draining)
            {
                drained = server.Drain;
            }
        }

        switch (phase)
        {
            case VllmServerPhase.Starting:
                await CancelStartAsync(server);
                try
                {
                    await server.Ready.Task.WaitAsync(ct);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // The cancelled start ends in a failure or a cancellation; either way it released or kept its holds itself.
                }

                // A process that became ready after the stop decision is drained by its start: wait for that verified teardown.
                _ = await server.Drain.WaitAsync(ct);
                return StoppedOrUnverified(server);
            case VllmServerPhase.Ready:
            case VllmServerPhase.Draining:
                return await drained.WaitAsync(ct) ? Completed() : UnverifiedResult();
            default:
                return Finish(server, await _supervisor.StopAsync(server.Generation, ct)) ? Completed() : UnverifiedResult();
        }
    }

    /// <inheritdoc />
    /// <remarks>A starting, serving or unconfirmed server is never stopped for a delete; an idle one is stopped and awaited.</remarks>
    public async Task<bool> TryStopServingAsync(string modelId, CancellationToken ct)
    {
        Task<bool> drained;
        lock (_sync)
        {
            switch (_current)
            {
                case null:
                    return true;
                case { } other when !SameModel(other, modelId):
                    return true;
                case { Phase: VllmServerPhase.Ready, Leases: 0 } idle:
                    drained = BeginDrain(idle, "its model is being deleted");
                    break;
                case { Phase: VllmServerPhase.Draining } draining:
                    drained = draining.Drain;
                    break;
                default:
                    return false;
            }
        }

        return await drained.WaitAsync(ct);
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

    private static VllmServerStartException Refusal(string message) =>
        new(message)
        {
            Failure = VllmServerStartFailure.Refused
        };

    private static VllmServerStartException Busy(string message) =>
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
            GpuWorkKind.ImageJob => "an image generation",
            _ => "other exclusive work"
        };

    /// <summary>The shared holder the gate refuses this server beside, for the refusal text only.</summary>
    private GpuWorkKind? BlockingSharedKind() =>
        _gate.Holders.Contains(GpuWorkKind.ImageJob) ? GpuWorkKind.ImageJob : null;

    /// <summary>The reservation: the share vLLM is told to take, as the builder rounds it, plus the CUDA context; and the host RAM need.</summary>
    private static ResourceFootprint Footprint(VllmServerStartRequest request, VllmCatalogEntry entry)
    {
        var utilization = VllmGpuMemoryUtilization.ComputeOrNull(request.GpuMemoryGiB, request.GpuMemoryTotalMiB)
                          ?? throw Refusal(
                              $"{entry.DisplayName} needs more than {VllmGpuMemoryUtilization.Maximum:P0} of this GPU's memory, so it cannot be served here.");
        return new ResourceFootprint((long)Math.Ceiling(utilization * request.GpuMemoryTotalMiB * Mib) + CudaContextBytes,
            (long)Math.Ceiling(entry.HostRamGiB * Gib));
    }

    private static VllmActionResult Completed() =>
        new()
        {
            Outcome = VllmActionOutcome.Completed
        };

    private static VllmActionResult UnverifiedResult() =>
        Refused(VllmActionOutcome.Failed, "The vLLM process could not be confirmed gone. Stop it again.");

    private static async Task CancelStartAsync(Server server)
    {
        try
        {
            await server.StartCancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The start already ended.
        }
    }

    /// <summary>A new Starting generation whose detached start task owns the holds it takes. Under the lock.</summary>
    private Server BeginStart(string modelId)
    {
        var server = new Server(this, ++_lastGeneration, modelId, _time.GetUtcNow(), CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
        {
            Leases = 1
        };
        _ = Task.Run(() => RunStartAsync(server), CancellationToken.None);
        return server;
    }

    private VllmServerLease Lease(Server server) =>
        new(server.Generation, () => ReleaseAsync(server));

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
                ArmIdleTimer(server);
            }
        }

        // Nobody waits for the start any more: a queued start releases its holds, a spawning one is killed.
        if (cancelStart)
        {
            BeforeAbandonedStartCancel?.Invoke();
            await CancelStartAsync(server);
        }
    }

    /// <summary>Under the lock.</summary>
    private void ArmIdleTimer(Server server)
    {
        DisarmIdleTimer(server);
        server.IdleTimer = _time.CreateTimer(state => OnIdleTimeout((Server)state!), server, IdleTimeout, Timeout.InfiniteTimeSpan);
    }

    private static void DisarmIdleTimer(Server server)
    {
        server.IdleTimer?.Dispose();
        server.IdleTimer = null;
    }

    private void OnIdleTimeout(Server server)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_current, server) && server is { Phase: VllmServerPhase.Ready, Leases: 0 })
            {
                _ = BeginDrain(server, string.Create(CultureInfo.InvariantCulture, $"it was idle for {IdleTimeout}"));
            }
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

    private VllmActionResult StoppedOrUnverified(Server server)
    {
        lock (_sync)
        {
            return ReferenceEquals(_current, server) ? UnverifiedResult() : Completed();
        }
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
            server.UseLock = _runtime.AcquireUseLockOrNull()
                             ?? throw Busy("The vLLM runtime is being installed, updated or removed. Try again when it finishes.");
            if (!VllmModelStore.IsRuntimeReady(_runtime.GetStatus()))
            {
                throw Refusal("The vLLM runtime is not installed, or this build needs an update of it. Install it in Node Settings.");
            }

            var models = _models();
            var entry = models.FindEntry(server.ModelId) ?? throw Refusal("Not a vLLM catalog model.");
            var request = await CreateStartRequestAsync(models, server, ct);
            var footprint = Footprint(request, entry);

            // The tenant is not registered yet, so this retry's wait can stop an idle Model Lab worker and never waits on this server.
            server.GateHold = await _gate.BeginSharedOrNullAsync(_broker, GpuWorkKind.VllmServer, ct)
                              ?? throw Busy($"The GPU is busy with {Describe(_gate.ExclusiveKind ?? BlockingSharedKind())}. Try again when it finishes.");
            _broker.RegisterTenant(server);
            server.TenantRegistered = true;

            ticket = await _loadAdmission.AcquireAsync(ct);

            // Fresh after the ticket: a load that finished while this start queued is in the live free figure, and nothing of ours is booked yet.
            await using (var scope = _scopes.CreateAsyncScope())
            {
                var fit = await scope.ServiceProvider.GetRequiredService<ICapacityService>().TryReserveFixedFootprintAsync(footprint, ct);
                reservation = fit.Reservation ?? throw Busy(fit.Refusal ?? "The vLLM server does not fit in the free GPU memory.");
            }

            var started = await _supervisor.StartAsync(request, OnExit, ct);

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
                server.Ready.TrySetException(Refusal("The vLLM server was stopped before it became ready."));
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

    private static async Task<VllmServerStartRequest> CreateStartRequestAsync(VllmModelStore models, Server server, CancellationToken ct)
    {
        // The start check runs under the model lock, so a delete or download of this model cannot interleave with it.
        // A missing root is an offline models volume, not a busy model: the start is refused with that reason and nothing is created.
        using var modelLock = await models.AcquireModelLockOrNullAsync(server.ModelId, TimeSpan.Zero, ct);
        if (modelLock is null)
        {
            if (Directory.Exists(models.Root))
            {
                throw Busy("A download, verification or delete of this model is running. Try again when it finishes.");
            }

            // The store's own rescan never runs on this path: without it the registry keeps offering the model until a poll or record write.
            _ = await models.RescanMissingAsync(ct);
            throw Busy(VllmModelStore.ModelsOffline);
        }

        try
        {
            return await models.CreateStartRequestAsync(server.ModelId, server.Generation, ct);
        }
        catch (InvalidOperationException exception)
        {
            throw new VllmServerStartException(exception.Message, exception)
            {
                Failure = VllmServerStartFailure.Refused
            };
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

        public VllmServerStarted? Started { get; set; }

        public IDisposable? UseLock { get; set; }

        public IDisposable? GateHold { get; set; }

        public bool TenantRegistered { get; set; }

        /// <summary>Set under the lock once nobody waits for this start or a Stop cancels it: no caller joins it from then on.</summary>
        public bool WindingDown { get; set; }

        public bool IsIdle => _owner.IsIdle(this);

        public void RequestPreemption() =>
            _owner.RequestPreemption(this);

        public Task<bool> WaitForReleaseAsync(TimeSpan bound, CancellationToken ct) =>
            _owner.WaitForReleaseAsync(this, bound, ct);

        public bool TryMarkHoldsReleased() =>
            Interlocked.Exchange(ref _holdsReleased, 1) == 0;
    }
}
