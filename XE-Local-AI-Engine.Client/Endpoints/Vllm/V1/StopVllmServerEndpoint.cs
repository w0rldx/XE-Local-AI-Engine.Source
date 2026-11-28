namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Stops the managed vLLM server and waits for its verified stop; with nothing running it completes at once.</summary>
/// <remarks>
///     Refusals are a typed 409: <c>busy</c> while a turn holds the server (unless <c>?force=true</c>) and <c>failed</c> when the
///     process group could not be confirmed gone (Stop again retries the kill).
/// </remarks>
public sealed class StopVllmServerEndpoint : Endpoint<StopVllmServerRequest, VllmStatusResponse>
{
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public StopVllmServerEndpoint(VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Vllm.ServerStop);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmStatusResponse>(StatusCodes.Status200OK)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(StopVllmServerRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (VllmBlockedEndpointSupport.BlockedOrNull(await _server.StopAsync(req.Force ?? false, ct)) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync((await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying), ct);
    }
}
