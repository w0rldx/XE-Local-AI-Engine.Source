namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>A model's typed launch options: the runtime's schema, the stored values (none set is automatic) and the notices about them.</summary>
public sealed class GetRuntimeModelOptionsEndpoint : Endpoint<RuntimeModelQueryRequest, RuntimeModelOptionsResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public GetRuntimeModelOptionsEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Runtimes.ModelOptions);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeModelOptionsResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(RuntimeModelQueryRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var target = await RuntimeEndpointSupport.ResolveModelAsync(_registry, req.ModelId, ct);
        if (!target.Runtime.TryGet<IRuntimeLaunchOptions>(out var options))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(target.Runtime, "take launch options"));
            return;
        }

        LaunchOptionValues values;
        try
        {
            values = await options.GetAsync(target.ArtifactKey, ct);
        }
        catch (ArgumentException exception) when (RuntimeEndpointSupport.IsUnknownModel(exception))
        {
            // The runtime's own "no such model" answer.
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.OkAsync(values.ToResponse(req.ModelId, options.SchemaFor(target.ArtifactKey), warnings: []), ct);
    }
}
