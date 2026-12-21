namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using Microsoft.AspNetCore.Mvc;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.ExceptionHandling;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Imports signed metadata. Payload installation requires a separate selection.</summary>
public sealed class ImportRuntimeVersionsEndpoint : Endpoint<ImportRuntimeVersionsRequest, RuntimeVersionListResponse>
{
    internal const int MaxBytes = 3 * 1024 * 1024;

    private readonly InferenceRuntimeRegistry _registry;

    public ImportRuntimeVersionsEndpoint(InferenceRuntimeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.VersionImport);
        Policies(NodeAuthorizationPolicies.Operator);
        RequestBinder(new RequestBinder<ImportRuntimeVersionsRequest>(BindingSource.JsonBody | BindingSource.RouteValues));
        Options(static builder => builder.WithMetadata(new RequestSizeLimitAttribute(MaxBytes))
                                         .AddEndpointFilter(static (context, next) => context.HttpContext.Request.ContentLength > MaxBytes
                                             ? ValueTask.FromResult<object?>(RequestBodyTooLargeProblem.Result("The catalog request exceeds 3 MiB."))
                                             : next(context)));
        Description(builder => builder
                               .Produces<RuntimeVersionListResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(ImportRuntimeVersionsRequest req, CancellationToken ct)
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

        var result = await versions.ImportAsync(req.Document!, ct);
        if (RuntimeEndpointSupport.RefusedOrNull(result.Outcome, result.Message) is { } refused)
        {
            await Send.ResultAsync(refused);
            return;
        }

        await Send.OkAsync((await versions.ListVersionsAsync(ct)).ToResponse(), ct);
    }
}
