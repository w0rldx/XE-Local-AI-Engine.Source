namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using System.Globalization;
using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class GetSwarmRoundEndpoint : Endpoint<SwarmRoundRequest, SwarmRoundDetail>
{
    private readonly SwarmService _service;

    public GetSwarmRoundEndpoint(SwarmService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Swarms.Round);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.ProducesProblemDetails(StatusCodes.Status400BadRequest)
                                      .Produces(StatusCodes.Status404NotFound));
    }

    public override async Task HandleAsync(SwarmRoundRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var ownerId = SwarmMapper.OwnerId(User);
        if (!long.TryParse(req.Ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal))
        {
            throw new SwarmValidationException("Choose a valid round number.");
        }

        await Send.OkAsync(await _service.RoundAsync(ownerId, req.WorkspaceId, ordinal, ct), ct);
    }
}
