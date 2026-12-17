namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SaveSwarmTemplateEndpoint : Endpoint<SwarmTemplateWrite, SwarmTemplateDetail>
{
    private readonly SwarmTemplates _service;

    public SaveSwarmTemplateEndpoint(SwarmTemplates service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Swarms.Templates);
        Policies(NodeAuthorizationPolicies.Operator);
        Options(SwarmRequestLimit.Apply);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest)
                                      .ProducesConflictProblemDetails()
                                      .ProducesProblem(StatusCodes.Status413PayloadTooLarge));
    }

    public override async Task HandleAsync(SwarmTemplateWrite req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        await Send.OkAsync(await _service.SaveAsync(ownerId, req, ct), ct);
    }
}
