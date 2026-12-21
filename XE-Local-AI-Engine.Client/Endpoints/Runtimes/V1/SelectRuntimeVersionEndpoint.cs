namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Selects an exact version against the observed generation, including for rollback.</summary>
public sealed class SelectRuntimeVersionEndpoint : Endpoint<SelectRuntimeVersionRequest, RuntimeVersionListResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public SelectRuntimeVersionEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.VersionSelect);
        Policies(NodeAuthorizationPolicies.Operator);
        RequestBinder(new RequestBinder<SelectRuntimeVersionRequest>(BindingSource.JsonBody | BindingSource.RouteValues));
        Description(builder => builder
                               .Produces<RuntimeVersionListResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(SelectRuntimeVersionRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (_registry.Find(Route<string>("runtimeId")) is not { } runtime)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (!runtime.TryGet<IRuntimeVersions>(out var versions))
        {
            await Send.ResultAsync(RuntimeEndpointSupport.Unsupported(runtime, "manage versions here"));
            return;
        }

        var result = await versions.SelectAsync(req.VersionId!, req.ExpectedGeneration!.Value, req.AllowDownload, ct);
        if (RuntimeEndpointSupport.RefusedOrNull(result.Outcome, result.Message) is { } refused)
        {
            await Send.ResultAsync(refused);
            return;
        }

        await Send.OkAsync((await versions.ListVersionsAsync(ct)).ToResponse(), ct);
    }
}
