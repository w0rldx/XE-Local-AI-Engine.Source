namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class GetSwarmArtifactEndpoint : Endpoint<SwarmArtifactRequest, SwarmArtifact>
{
    private readonly SwarmService _service;

    public GetSwarmArtifactEndpoint(SwarmService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Swarms.Artifact);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.Produces(StatusCodes.Status404NotFound)
                                      .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(SwarmArtifactRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        await Send.OkAsync(await _service.ReadArtifactAsync(ownerId, req.WorkspaceId, req.RevisionId, ct), ct);
    }
}
