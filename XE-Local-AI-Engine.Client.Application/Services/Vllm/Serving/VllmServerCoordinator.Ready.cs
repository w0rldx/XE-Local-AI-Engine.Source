namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using System.Diagnostics.CodeAnalysis;

public sealed partial class VllmServerCoordinator
{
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
        lock (_sync)
        {
            if (!_disposed
                && _current is { Phase: VllmServerPhase.Ready } server
                && SameModel(server, modelId)
                && MayServe(server.Launch.LaunchKey, models, modelId))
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
}
