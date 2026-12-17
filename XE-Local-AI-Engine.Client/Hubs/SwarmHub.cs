namespace XE_Local_AI_Engine.Client.Hubs;

using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = NodeAuthorizationPolicies.Operator)]
public sealed class SwarmHub : Hub
{
    private readonly SwarmService _service;

    public SwarmHub(SwarmService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public async Task<SwarmSubscription> SubscribeWorkspace(Guid workspaceId, long after)
    {
        var token = Context.ConnectionAborted;
        try
        {
            var owner = SwarmMapper.OwnerId(Context.User);
            var workspace = await _service.GetAsync(owner, workspaceId, token);
            if (after < 0 || after > workspace.Version)
            {
                throw new HubException("Invalid workspace replay cursor.");
            }

            // Join before replay. A concurrent commit can appear on both paths and is keyed by its durable sequence.
            await Groups.AddToGroupAsync(Context.ConnectionId, Group(workspaceId), token);
            var events = await _service.EventsAsync(owner, workspaceId, after, token);
            var live = await _service.LiveAttemptsAsync(owner, workspaceId, token);
            return new SwarmSubscription
            {
                WorkspaceId = workspaceId,
                Events = [.. events.Select(SwarmMapper.ToResponse)],
                LastSequence = Math.Max(workspace.Version, events.Count == 0 ? after : events[^1].Sequence),
                Live = live.Count == 0 ? null : live[0],
                LiveAttempts = live
            };
        }
        catch (SwarmNotFoundException exception)
        {
            throw new HubException("Workspace not found.", exception);
        }
    }

    public Task<IReadOnlyList<SwarmUpdateEventArgs>> ReadPreviews(Guid workspaceId) =>
        _service.LiveAttemptsAsync(SwarmMapper.OwnerId(Context.User), workspaceId, Context.ConnectionAborted);

    public async IAsyncEnumerable<string> WatchSummary(Guid workspaceId, Guid attemptId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Context.ConnectionAborted);
        await foreach (var delta in _service.WatchSummaryAsync(SwarmMapper.OwnerId(Context.User), workspaceId, attemptId, lifetime.Token))
        {
            yield return delta;
        }
    }

    public Task UnsubscribeWorkspace(Guid workspaceId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(workspaceId), Context.ConnectionAborted);

    internal static string Group(Guid workspaceId) =>
        $"swarm-{workspaceId:N}";
}
