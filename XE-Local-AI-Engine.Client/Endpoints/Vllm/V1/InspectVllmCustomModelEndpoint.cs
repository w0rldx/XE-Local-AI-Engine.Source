namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>The pre-check of a Hugging Face repo at the commit its default branch points at now; it reads metadata and the small files, never a weight byte.</summary>
/// <remarks>A refused repo is a 200 report with its refusal; the report names the row to use when the repo is already added or in the catalog.</remarks>
public sealed class InspectVllmCustomModelEndpoint : Endpoint<InspectVllmCustomModelRequest, VllmCustomModelReportResponse>
{
    private readonly VllmCustomModelFacade _custom;

    public InspectVllmCustomModelEndpoint(VllmCustomModelFacade custom)
    {
        _custom = custom;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Vllm.CustomModelInspect);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.Produces<VllmCustomModelReportResponse>(StatusCodes.Status200OK));
    }

    public override async Task HandleAsync(InspectVllmCustomModelRequest req, CancellationToken ct)
    {
        await Send.OkAsync((await _custom.InspectAsync(req.RepoId, ct)).ToResponse(), ct);
    }
}
