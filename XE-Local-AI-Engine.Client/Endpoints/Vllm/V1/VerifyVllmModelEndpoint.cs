namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Starts the load test of a downloaded catalog model, detached; the returned status shows the row <c>verifying</c> and the server starting.</summary>
/// <remarks>404 for an unknown catalog id. Refusals are a typed 409: <c>unsupported</c>, <c>busy</c> (a verification already runs, or the server serves another model for a turn) and <c>failed</c> (not downloaded, or no ready runtime).</remarks>
public sealed class VerifyVllmModelEndpoint : EndpointWithoutRequest<VllmStatusResponse>
{
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public VerifyVllmModelEndpoint(VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Vllm.ModelVerify);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmStatusResponse>(StatusCodes.Status200OK)
                               .Produces(StatusCodes.Status404NotFound)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var id = Route<string>("id");
        if (VllmCatalog.Find(id) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var status = await _vllm.GetStatusAsync(ct);
        var result = status.State == VllmRuntimeState.Unsupported
            ? new VllmActionResult
            {
                Outcome = VllmActionOutcome.Unsupported,
                Message = status.Reason
            }
            : await _loadTest.StartAsync(id!, ct);
        if (VllmBlockedEndpointSupport.BlockedOrNull(result) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync((await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying), ct);
    }
}
