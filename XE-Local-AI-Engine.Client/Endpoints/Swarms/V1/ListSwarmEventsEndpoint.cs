namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class ListSwarmEventsEndpoint : Endpoint<SwarmEventsRequest, SwarmEventsResponse>
{
    private readonly SwarmService _service;

    public ListSwarmEventsEndpoint(SwarmService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Swarms.Events);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest)
                                      .Produces(StatusCodes.Status404NotFound));
    }

    public override async Task HandleAsync(SwarmEventsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        await Send.OkAsync(new SwarmEventsResponse
        {
            Events = [.. (await _service.EventsAsync(ownerId, req.WorkspaceId, req.After, ct)).Select(SwarmMapper.ToResponse)]
        }, ct);
    }
}
