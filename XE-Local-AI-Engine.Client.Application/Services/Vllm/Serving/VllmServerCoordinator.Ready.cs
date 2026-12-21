namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;

public sealed partial class VllmServerCoordinator
{
    internal static readonly TimeSpan IdlePolicyInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     A lease on the ready generation already serving <paramref name="modelId" /> under its verified launch, for inspection
    ///     that must not load anything: never a start, a join or a drain.
    /// </summary>
    /// <returns><see langword="false" /> when no ready generation serves the model, or its launch key is not the stored passed verification.</returns>
    public bool TryAcquireReady(string modelId, [NotNullWhen(true)] out VllmServerLease? lease)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        // Resolved outside the lock: the first resolution may construct the store.
        var models = _models();
        var currentKey = models.CurrentLaunchKeyOrNull(modelId);
        lock (_sync)
        {
            if (!_disposed
                && _current is { Phase: VllmServerPhase.Ready } server
                && SameModel(server, modelId)
                && MayGrant(server.Launch.LaunchKey, currentKey, serving: true, models, modelId))
            {
                server.Leases++;
                DisarmIdleTimer(server);
                lease = Lease(server);
                return true;
            }
        }

        lease = null;
        return false;
    }

    // Another node may revoke an idle version without generating a local StateChanged event.
    private void ArmIdleTimer(Server server)
    {
        DisarmIdleTimer(server);
        var since = _time.GetTimestamp();
        server.IdleSince = since;
        server.IdleTimer = _time.CreateTimer(_ => CheckIdle(server, since), null,
            IdleTimeout < IdlePolicyInterval ? IdleTimeout : IdlePolicyInterval, Timeout.InfiniteTimeSpan);
    }

    private static void DisarmIdleTimer(Server server)
    {
        server.IdleTimer?.Dispose();
        server.IdleTimer = null;
    }

    private void CheckIdle(Server server, long since)
    {
        bool blocked;
        try
        {
            blocked = _runtime.GetStatus().BlockedReason is not null;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not check the shared vLLM policy. Draining the idle server.");
            blocked = true;
        }

        lock (_sync)
        {
            if (!ReferenceEquals(_current, server) || server is not { Phase: VllmServerPhase.Ready, Leases: 0 }
                                                   || server.IdleSince != since || server.IdleTimer is null)
            {
                return;
            }

            var remaining = IdleTimeout - _time.GetElapsedTime(since);
            if (blocked || remaining <= TimeSpan.Zero)
            {
                _ = BeginDrain(server, blocked
                    ? "the shared runtime policy blocks this environment"
                    : string.Create(CultureInfo.InvariantCulture, $"it was idle for {IdleTimeout}"));
                return;
            }

            server.IdleTimer.Change(remaining < IdlePolicyInterval ? remaining : IdlePolicyInterval, Timeout.InfiniteTimeSpan);
        }
    }
}
