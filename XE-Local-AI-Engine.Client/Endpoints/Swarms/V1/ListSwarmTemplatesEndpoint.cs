namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class ListSwarmTemplatesEndpoint : Endpoint<ListSwarmsRequest, ListSwarmTemplatesResponse>
{
    private readonly SwarmTemplates _service;

    public ListSwarmTemplatesEndpoint(SwarmTemplates service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Swarms.Templates);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest));
    }

    public override async Task HandleAsync(ListSwarmsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        await Send.OkAsync(new ListSwarmTemplatesResponse
        {
            Templates = await _service.ListAsync(ownerId, req.Offset, ct)
        }, ct);
    }
}
