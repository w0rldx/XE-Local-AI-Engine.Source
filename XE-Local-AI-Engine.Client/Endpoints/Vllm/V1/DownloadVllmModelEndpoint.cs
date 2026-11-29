namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Starts (or resumes) the staged download of a catalog or added model; the returned status shows it <c>Downloading</c>. A downloaded model is left as it is.</summary>
/// <remarks>404 for an unknown id. Refusals are a typed 409: <c>unsupported</c> (platform, multi-GPU or compute capability), <c>busy</c>, <c>disk</c> and <c>failed</c>.</remarks>
public sealed class DownloadVllmModelEndpoint : EndpointWithoutRequest<VllmStatusResponse>
{
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public DownloadVllmModelEndpoint(VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Vllm.ModelDownload);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmStatusResponse>(StatusCodes.Status200OK)
                               .Produces(StatusCodes.Status404NotFound)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var id = Route<string>("id");
        if (_models.FindEntry(id) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (VllmBlockedEndpointSupport.BlockedOrNull(await _models.StartDownloadAsync(id!, ct)) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync((await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying), ct);
    }
}
