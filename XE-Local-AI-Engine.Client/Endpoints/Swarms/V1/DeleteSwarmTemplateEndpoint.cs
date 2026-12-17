namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class DeleteSwarmTemplateEndpoint : Endpoint<DeleteSwarmTemplateRequest>
{
    private readonly SwarmTemplates _service;

    public DeleteSwarmTemplateEndpoint(SwarmTemplates service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Delete(LocalApiRoutes.Swarms.Template);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest)
                                      .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(DeleteSwarmTemplateRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        await _service.DeleteAsync(ownerId, req.TemplateId, req.Version, ct);
        await Send.NoContentAsync(ct);
    }
}
