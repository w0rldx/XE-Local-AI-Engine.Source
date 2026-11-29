namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Replaces an added model's launch settings, checked against this GPU from its stored facts (no network). A change clears its verification.</summary>
/// <remarks>
///     404 for an unknown id. Refusals are a typed 409: <c>refused</c> (a catalog model), <c>unsupported</c>, <c>busy</c> (a
///     transfer, delete or serving turn) and <c>failed</c> (settings that break a limit or do not fit, an invalid row).
/// </remarks>
public sealed class UpdateVllmCustomModelEndpoint : Endpoint<UpdateVllmCustomModelRequest, VllmCustomModelChangeResponse>
{
    private readonly VllmCustomModelFacade _custom;
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public UpdateVllmCustomModelEndpoint(VllmCustomModelFacade custom, VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _custom = custom;
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Patch(LocalApiRoutes.Vllm.Model);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmCustomModelChangeResponse>(StatusCodes.Status200OK)
                               .Produces(StatusCodes.Status404NotFound)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(UpdateVllmCustomModelRequest req, CancellationToken ct)
    {
        var id = Route<string>("id");
        if (_models.FindEntry(id) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var result = await _custom.UpdateAsync(id!, req.Overrides.ToOverrides(), ct);
        if (VllmBlockedEndpointSupport.BlockedOrNull(result) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync(new VllmCustomModelChangeResponse
        {
            Id = id!,
            Warning = result.Message,
            Status = (await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying)
        }, ct);
    }
}
