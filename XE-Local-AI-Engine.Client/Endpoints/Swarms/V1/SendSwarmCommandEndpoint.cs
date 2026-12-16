namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SendSwarmCommandEndpoint : Endpoint<SwarmCommandRequest, SwarmEventResponse>
{
    private readonly SwarmService _service;

    public SendSwarmCommandEndpoint(SwarmService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Swarms.Commands);
        Policies(NodeAuthorizationPolicies.Operator);
        Options(SwarmRequestLimit.Apply);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest)
                                      .Produces(StatusCodes.Status404NotFound)
                                      .ProducesConflictProblemDetails()
                                      .ProducesProblem(StatusCodes.Status413PayloadTooLarge));
    }

    public override async Task HandleAsync(SwarmCommandRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        await Send.OkAsync((await _service.CommandAsync(ownerId, req.WorkspaceId, req.Command ?? throw new SwarmValidationException("A command is required."), ct)).ToResponse(), ct);
    }
}
