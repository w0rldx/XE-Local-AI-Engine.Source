namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Resets a model's launch options to the runtime's automatic values and answers them.</summary>
public sealed class ResetRuntimeModelOptionsEndpoint : Endpoint<RuntimeModelQueryRequest, RuntimeModelOptionsResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public ResetRuntimeModelOptionsEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Delete(LocalApiRoutes.Runtimes.ModelOptions);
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

        try
        {
            await options.ResetAsync(target.ArtifactKey, ct);
        }
        catch (ArgumentException exception) when (RuntimeEndpointSupport.IsUnknownModel(exception))
        {
            // The runtime's own "no such model" answer.
            await Send.NotFoundAsync(ct);
            return;
        }
        catch (InvalidOperationException exception)
        {
            // The runtime refused the reset; its message is operator-safe.
            await Send.ResultAsync(RuntimeEndpointSupport.RefusedOrNull(RuntimeActionOutcome.Failed, exception.Message)!);
            return;
        }

        await Send.OkAsync((await options.GetAsync(target.ArtifactKey, ct)).ToResponse(req.ModelId, options.SchemaFor(target.ArtifactKey), warnings: []), ct);
    }
}
