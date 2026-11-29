namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Adds a Hugging Face repo as confirmed from its inspect and starts its download; the returned status shows it <c>Downloading</c>.</summary>
/// <remarks>
///     The server inspects again at the submitted commit. Refusals are a typed 409: <c>refused</c> (a refusal the inspect found,
///     another digest or byte count, a missing publisher confirmation), <c>unsupported</c>, <c>busy</c>, <c>disk</c> and
///     <c>failed</c> (already added, in the catalog, settings that do not fit).
/// </remarks>
public sealed class AddVllmCustomModelEndpoint : Endpoint<AddVllmCustomModelRequest, VllmCustomModelChangeResponse>
{
    private readonly VllmCustomModelFacade _custom;
    private readonly VllmLoadTest _loadTest;
    private readonly VllmModelStore _models;
    private readonly VllmServerCoordinator _server;
    private readonly VllmFacade _vllm;

    public AddVllmCustomModelEndpoint(VllmCustomModelFacade custom, VllmFacade vllm, VllmModelStore models, VllmServerCoordinator server, VllmLoadTest loadTest)
    {
        _custom = custom;
        _vllm = vllm;
        _models = models;
        _server = server;
        _loadTest = loadTest;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Vllm.CustomModels);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<VllmCustomModelChangeResponse>(StatusCodes.Status200OK)
                               .Produces<VllmBlockedResponse>(StatusCodes.Status409Conflict));
    }

    public override async Task HandleAsync(AddVllmCustomModelRequest req, CancellationToken ct)
    {
        var result = await _custom.AddAsync(new VllmCustomModelAddition
        {
            RepoId = req.RepoId,
            Revision = req.Revision,
            ManifestDigest = req.ManifestDigest,
            ConfirmedDownloadBytes = req.ConfirmedDownloadBytes,
            ConfirmUnverifiedPublisher = req.ConfirmUnverifiedPublisher,
            Overrides = req.Overrides?.ToOverrides()
        }, ct);
        if (VllmBlockedEndpointSupport.BlockedOrNull(result) is { } blocked)
        {
            await Send.ResultAsync(blocked);
            return;
        }

        await Send.OkAsync(new VllmCustomModelChangeResponse
        {
            // An accepted add validated the repo, so its id derives.
            Id = VllmCustomModelDefinition.DeriveId(req.RepoId.Trim()),
            Warning = result.Message,
            Status = (await _vllm.GetStatusAsync(ct)).ToResponse(_models.GetStatus(), _server.State, _loadTest.Verifying)
        }, ct);
    }
}
