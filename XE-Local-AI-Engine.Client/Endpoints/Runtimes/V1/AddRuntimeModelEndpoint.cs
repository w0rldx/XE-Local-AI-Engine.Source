namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The confirmed add: the runtime inspects again, registers the model and starts its download in one action, and answers its routing id.</summary>
/// <remarks>
///     A curated model is named by its catalog id alone and downloads what the trusted catalog pins; a searched one carries what its inspect
///     reported, and a changed file, digest or size is refused before any weight byte moves. 404 for an unknown runtime or curated id; any
///     other refusal is a 409 naming its outcome. llama.cpp adds by repository and file only: a curated GGUF is added from its inspect.
/// </remarks>
public sealed class AddRuntimeModelEndpoint : Endpoint<AddRuntimeModelRequest, AddRuntimeModelResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public AddRuntimeModelEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.Models);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<AddRuntimeModelResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(AddRuntimeModelRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (_registry.Find(req.RuntimeId) is not { } runtime)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (!runtime.TryGet<IRuntimeArtifacts>(out var artifacts))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(runtime, "add models"));
            return;
        }

        var result = await artifacts.AddAsync(new RuntimeAddRequest
        {
            SourceArtifactKey = req.SourceArtifactKey,
            ConfirmedDerivedBytes = req.ConfirmedDerivedBytes,
            CatalogModelId = req.CatalogModelId?.Trim(),
            Repo = req.Repo?.Trim(),
            Revision = req.Revision?.Trim(),
            VariantId = req.VariantId,
            IncludeProjector = req.IncludeProjector ?? true,
            ManifestDigest = req.ManifestDigest?.Trim(),
            ConfirmedDownloadBytes = req.ConfirmedDownloadBytes,
            ConfirmUnverifiedPublisher = req.ConfirmUnverifiedPublisher ?? false,
            Role = req.Role ?? RuntimeArtifactRole.Unspecified
        }, ct);
        if (RuntimeEndpointSupport.RefusedOrNull(result.Outcome, result.Message) is { } refused)
        {
            await Send.ResultAsync(refused);
            return;
        }

        await Send.OkAsync(new AddRuntimeModelResponse
        {
            RoutingModelId = result.RoutingModelId ?? throw new InvalidOperationException($"The {runtime.Descriptor.DisplayName} runtime accepted an add without naming the model."),
            Message = result.Message
        }, ct);
    }
}
