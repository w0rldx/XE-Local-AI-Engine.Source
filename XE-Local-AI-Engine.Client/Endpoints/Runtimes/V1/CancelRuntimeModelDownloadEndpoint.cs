namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Cancels a model's running download.</summary>
/// <remarks>404 when no download of the model runs; a runtime whose downloads cannot be cancelled (vLLM resumes instead) is a 409 <c>Unsupported</c>.</remarks>
public sealed class CancelRuntimeModelDownloadEndpoint : Endpoint<RuntimeModelRequest, RuntimeModelActionResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public CancelRuntimeModelDownloadEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.ModelCancel);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeModelActionResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(RuntimeModelRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var target = await RuntimeEndpointSupport.ResolveModelAsync(_registry, req.ModelId!, ct);
        if (!target.Runtime.TryGet<IRuntimeArtifacts>(out var artifacts))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(target.Runtime, "download models"));
            return;
        }

        var result = await artifacts.CancelDownloadAsync(target.ArtifactKey, ct);
        if (RuntimeEndpointSupport.RefusedOrNull(result.Outcome, result.Message) is { } refused)
        {
            await Send.ResultAsync(refused);
            return;
        }

        await Send.OkAsync(new RuntimeModelActionResponse
        {
            Outcome = result.Outcome,
            Message = result.Message
        }, ct);
    }
}
