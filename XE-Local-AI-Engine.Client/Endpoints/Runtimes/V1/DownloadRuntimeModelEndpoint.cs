namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Retries or resumes a model's download from what its runtime kept of the confirmed add; a running download is joined, never started twice.</summary>
/// <remarks>
///     Nothing is rebuilt from the key: a llama.cpp download whose choices were lost in a restart is refused (add it again from search),
///     a vLLM record carries its pin or definition. 404 for a model the runtime does not have; a stale id is the stale-reference 409.
/// </remarks>
public sealed class DownloadRuntimeModelEndpoint : Endpoint<RuntimeModelRequest, RuntimeModelActionResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public DownloadRuntimeModelEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.ModelDownload);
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

        var result = await artifacts.DownloadAsync(target.ArtifactKey, ct);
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
