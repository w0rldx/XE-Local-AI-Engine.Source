namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Inspects a repository for one runtime: its variants with their fit, and what refuses or warns about an add. No weight byte is fetched.</summary>
/// <remarks>404 for an unknown runtime. A refused repository, and one the Hub could not be asked about, is a 200 report with its refusals.</remarks>
public sealed class InspectRuntimeArtifactEndpoint : Endpoint<InspectRuntimeArtifactRequest, RuntimeInspectionResponse>
{
    private readonly ILogger<InspectRuntimeArtifactEndpoint> _logger;
    private readonly InferenceRuntimeRegistry _registry;

    public InspectRuntimeArtifactEndpoint(InferenceRuntimeRegistry registry, ILogger<InspectRuntimeArtifactEndpoint> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _logger = logger;
    }

    public override void Configure()
    {
        Post(LocalApiRoutes.Runtimes.Inspect);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeInspectionResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest)
                               .Produces(StatusCodes.Status404NotFound)
                               .ProducesConflictProblemDetails());
    }

    public override async Task HandleAsync(InspectRuntimeArtifactRequest req, CancellationToken ct)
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

        var repo = req.Repo!.Trim();
        RuntimeInspection inspection;
        try
        {
            inspection = await artifacts.InspectAsync(new RuntimeInspectRequest
            {
                Repo = repo
            }, ct);
        }
        catch (Exception exception) when (exception is HttpRequestException or HuggingFaceDownloadException or TimeoutException
                                              || (exception is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(exception, "The {RuntimeId} inspection could not reach Hugging Face.", runtime.RuntimeId);
            inspection = new RuntimeInspection
            {
                Repo = repo,
                IsGated = false,
                IsTrustedPublisher = false,
                Variants = [],
                HasProjector = false,
                Refusals =
                [
                    new RuntimeInspectionIssue
                    {
                        Code = "unreachable",
                        Message = "Hugging Face could not be reached. Try again."
                    }
                ],
                Warnings = [],
                DetectedCapabilities = []
            };
        }

        await Send.OkAsync(inspection.ToResponse(runtime.RuntimeId), ct);
    }
}
