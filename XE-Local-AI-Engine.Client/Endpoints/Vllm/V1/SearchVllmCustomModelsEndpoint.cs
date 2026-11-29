namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Searches the Hub's public text-generation safetensors repos for the add panel. An unreachable Hub answers an empty list, never a 500.</summary>
public sealed class SearchVllmCustomModelsEndpoint : Endpoint<SearchVllmCustomModelsRequest, SearchVllmCustomModelsResponse>
{
    private readonly VllmCustomModelFacade _custom;
    private readonly ILogger<SearchVllmCustomModelsEndpoint> _logger;

    public SearchVllmCustomModelsEndpoint(VllmCustomModelFacade custom, ILogger<SearchVllmCustomModelsEndpoint> logger)
    {
        _custom = custom;
        _logger = logger;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Vllm.CustomModelSearch);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.Produces<SearchVllmCustomModelsResponse>(StatusCodes.Status200OK));
    }

    public override async Task HandleAsync(SearchVllmCustomModelsRequest req, CancellationToken ct)
    {
        IReadOnlyList<VllmCustomModelSearchHit> repos;
        try
        {
            repos = await _custom.SearchAsync(req.Q, req.Sort, req.Limit ?? VllmCustomModelFacade.MaxSearchResults, ct);
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(exception, "The vLLM custom-model search could not reach Hugging Face.");
            repos = [];
        }

        await Send.OkAsync(new SearchVllmCustomModelsResponse
        {
            Items = [.. repos.Select(static repo => repo.ToResponse())]
        }, ct);
    }
}
