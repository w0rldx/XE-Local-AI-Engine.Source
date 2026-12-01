namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Runtimes;

/// <summary>Every registered runtime, ordered by id, with its setup status: what the runtime cards show.</summary>
/// <remarks>A llama.cpp runtime that is not installed still serves: its binary is fetched the first time a model starts.</remarks>
public sealed class ListRuntimesEndpoint : EndpointWithoutRequest<RuntimeListResponse>
{
    private readonly ILogger<ListRuntimesEndpoint> _logger;
    private readonly InferenceRuntimeRegistry _registry;

    public ListRuntimesEndpoint(InferenceRuntimeRegistry registry, ILogger<ListRuntimesEndpoint> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _logger = logger;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Runtimes.List);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.Produces<RuntimeListResponse>());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var runtimes = new List<RuntimeResponse>();
        foreach (var runtime in _registry.All)
        {
            runtimes.Add(runtime.ToResponse(await RuntimeEndpointSupport.ReadSetupAsync(runtime, _logger, ct)));
        }

        await Send.OkAsync(new RuntimeListResponse
        {
            Runtimes = runtimes
        }, ct);
    }
}
