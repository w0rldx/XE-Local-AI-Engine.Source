namespace XE_Local_AI_Engine.Client.Hubs;

using Microsoft.AspNetCore.SignalR;
using XE_Local_AI_Engine.Client.Services.Swarms;

internal sealed class SwarmHubEventRelay : HubEventRelay<SwarmUpdateEventArgs, SwarmHub>
{
    private readonly SwarmSignals _signals;

    public SwarmHubEventRelay(SwarmSignals signals, IHubContext<SwarmHub> hubContext, ILogger<SwarmHubEventRelay> logger)
        : base(hubContext, logger, 32, "SwarmChanged", static update => SwarmHub.Group(update.WorkspaceId),
            static (log, update) => log.LogWarning("Swarm relay saturated for {WorkspaceId} at version {Version}.", update.WorkspaceId, update.Version))
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals;
    }

    protected override void Subscribe() =>
        _signals.Updated += OnUpdated;

    protected override void Unsubscribe() =>
        _signals.Updated -= OnUpdated;

    private void OnUpdated(object? sender, SwarmUpdateEventArgs update) =>
        Enqueue(update);
}
