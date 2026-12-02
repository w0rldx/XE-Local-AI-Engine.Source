namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using static VllmActionRefusal;

public sealed partial class VllmServerCoordinator
{
    /// <summary>The operator's Stop: refused while a lease is held or a start is being prepared unless <paramref name="force" />; retries an unverified kill.</summary>
    public async Task<VllmActionResult> StopAsync(bool force, CancellationToken ct)
    {
        Server? server;
        VllmServerPhase phase;
        var drained = Task.FromResult(result: false);
        Preflight? preflight;
        lock (_sync)
        {
            server = _current;
            phase = server?.Phase ?? VllmServerPhase.Stopped;
            preflight = _preparing;

            // A preflight is a caller about to start, so it counts as a lease.
            if (!force && (preflight is not null || server is { Phase: VllmServerPhase.Starting or VllmServerPhase.Ready, Leases: > 0 }))
            {
                return Refused(VllmActionOutcome.Busy, "A turn is using the vLLM server. Wait for it to finish, or force the stop.");
            }

            _stops++;

            if (preflight is not null)
            {
                // Status shows it stopped; its caller and waiters see _stops moved under the lock before they may begin a start.
                preflight.Stopped = true;
                _logger.LogInformation("Cancelling the vLLM start preflight: the operator stopped it.");
            }

            if (server is { Phase: VllmServerPhase.Starting })
            {
                server.WindingDown = true;
                _logger.LogInformation("Cancelling the vLLM start for {ModelId} (generation {Generation}): the operator stopped it.", server.ModelId, server.Generation);
            }
            else if (server is { Phase: VllmServerPhase.Ready })
            {
                drained = BeginDrain(server, "the operator stopped it");
            }
            else if (server is { Phase: VllmServerPhase.Draining })
            {
                drained = server.Drain;
            }
        }

        if (preflight is not null)
        {
            await CancelPreflightAsync(preflight);
        }

        if (server is null)
        {
            return Completed();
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
    /// <remarks>A starting, serving or unconfirmed server is never stopped for a delete or edit; an idle one is stopped and awaited.</remarks>
    public async Task<bool> TryStopServingAsync(string modelId, string reason, CancellationToken ct)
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
                    drained = BeginDrain(idle, reason);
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

    private static async Task CancelPreflightAsync(Preflight preflight)
    {
        try
        {
            await preflight.Cancellation.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The preflight already ended.
        }
    }

    private static VllmServerStartException StoppedBeforeReady() =>
        Refusal("The vLLM server was stopped before it became ready.");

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

    private VllmActionResult StoppedOrUnverified(Server server)
    {
        lock (_sync)
        {
            return ReferenceEquals(_current, server) ? UnverifiedResult() : Completed();
        }
    }

    /// <summary>The start preflight in flight: its waiters, and the cancellation a forced Stop fires.</summary>
    private sealed class Preflight
    {
        public Preflight(string modelId, DateTimeOffset startedAtUtc)
        {
            ModelId = modelId;
            StartedAtUtc = startedAtUtc;
        }

        public string ModelId { get; }

        public DateTimeOffset StartedAtUtc { get; }

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Disposed by its caller when the preflight ends.</summary>
        public CancellationTokenSource Cancellation { get; } = new();

        /// <summary>Set under the coordinator's lock by a forced Stop: the status no longer shows it while its caller winds down.</summary>
        public bool Stopped { get; set; }
    }
}
