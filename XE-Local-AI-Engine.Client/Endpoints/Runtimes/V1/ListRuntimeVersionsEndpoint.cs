namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Reads the local version inventory without refreshing or installing anything.</summary>
public sealed class ListRuntimeVersionsEndpoint : Endpoint<ListRuntimeVersionsRequest, RuntimeVersionListResponse>
{
    private readonly InferenceRuntimeRegistry _registry;

    public ListRuntimeVersionsEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Runtimes.Versions);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeVersionListResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(ListRuntimeVersionsRequest req, CancellationToken ct)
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

        await Send.OkAsync((await versions.ListVersionsAsync(ct)).ToResponse(), ct);
    }
}
