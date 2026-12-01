namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Starts the per-node load test of a downloaded model and answers its verification status; the run outlives the request and is polled.</summary>
/// <remarks>404 for a model the runtime does not have; a busy model or one this node cannot run is a 409 naming its outcome.</remarks>
public sealed class VerifyRuntimeModelEndpoint : Endpoint<RuntimeModelRequest, RuntimeVerificationResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public VerifyRuntimeModelEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.ModelVerify);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeVerificationResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(RuntimeModelRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var target = await RuntimeEndpointSupport.ResolveModelAsync(_registry, req.ModelId!, ct);
        if (!target.Runtime.TryGet<IRuntimeVerification>(out var verification))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(target.Runtime, "verify models"));
            return;
        }

        var result = await verification.StartAsync(target.ArtifactKey, ct);
        if (RuntimeEndpointSupport.RefusedOrNull(result.Outcome, result.Message) is { } refused)
        {
            await Send.ResultAsync(refused);
            return;
        }

        await Send.OkAsync((await verification.GetAsync(target.ArtifactKey, ct)).ToResponse(), ct);
    }
}
