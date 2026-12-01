namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Whether an installed model fits this node, optionally at a context size; an estimate, never a placement.</summary>
/// <remarks>A model the runtime cannot estimate (not installed, memory not measured yet) answers <c>Unknown</c> with its reason.</remarks>
public sealed class EstimateRuntimeFitEndpoint : Endpoint<EstimateRuntimeFitRequest, RuntimeFitResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public EstimateRuntimeFitEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.Fit);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeFitResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(EstimateRuntimeFitRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var target = await RuntimeEndpointSupport.ResolveModelAsync(_registry, req.ModelId!, ct);
        if (!target.Runtime.TryGet<IRuntimeFit>(out var fit))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(target.Runtime, "estimate fit"));
            return;
        }

        await Send.OkAsync((await fit.EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = target.ArtifactKey,
            ContextTokens = req.ContextTokens
        }, ct)).ToResponse(), ct);
    }
}
