namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Starts the vLLM runtime install, or an update over the adopted runtime; the returned status shows it <c>Installing</c>.</summary>
/// <remarks>Refusals are a typed 409: <c>unsupported</c> off-platform or on a multi-GPU node, <c>busy</c>, <c>disk</c> and <c>prerequisites</c>.</remarks>
public sealed class InstallVllmRuntimeEndpoint : EndpointWithoutRequest<VllmStatusResponse>
{
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public InstallVllmRuntimeEndpoint(VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Vllm.RuntimeInstall);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmStatusResponse>(StatusCodes.Status200OK)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (VllmBlockedEndpointSupport.BlockedOrNull(await _vllm.InstallAsync(ct)) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync((await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying), ct);
    }
}
