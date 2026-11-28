namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Deletes the vLLM runtime directory (venv, caches, record); downloaded models and the lock file stay.</summary>
/// <remarks>Refusals are a typed 409: <c>unsupported</c>, <c>busy</c> (an install, or a server holding the runtime) and <c>failed</c>.</remarks>
public sealed class RemoveVllmRuntimeEndpoint : EndpointWithoutRequest<VllmStatusResponse>
{
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public RemoveVllmRuntimeEndpoint(VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Delete(LocalApiRoutes.Vllm.Runtime);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmStatusResponse>(StatusCodes.Status200OK)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (VllmBlockedEndpointSupport.BlockedOrNull(await _vllm.RemoveAsync(ct)) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync((await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying), ct);
    }
}
