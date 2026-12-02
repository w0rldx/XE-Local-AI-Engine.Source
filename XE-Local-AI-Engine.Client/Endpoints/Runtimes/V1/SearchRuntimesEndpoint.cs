namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.ModelFit.Catalog;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>One search across every runtime: a section each, then the curated catalog's matching models with each runtime's tested configuration.</summary>
/// <remarks>
///     A runtime that is not supported here answers its state and reason and is not searched; an unreachable Hub empties only its
///     section. The catalog is merged per model at query time: a seed entry carries its GGUF, the vLLM catalog row naming it
///     joins it, and a vLLM row no seed entry names is a card of its own. Launch data never comes from the seed.
/// </remarks>
public sealed class SearchRuntimesEndpoint : Endpoint<RuntimeSearchRequest, RuntimeSearchResponse>
{
    private const string SearchUnreachable = "Hugging Face could not be reached. Try again.";

    private readonly IModelCatalogProvider _catalog;
    private readonly ILogger<SearchRuntimesEndpoint> _logger;
    private readonly InferenceRuntimeRegistry _registry;

    public SearchRuntimesEndpoint(InferenceRuntimeRegistry registry, IModelCatalogProvider catalog, ILogger<SearchRuntimesEndpoint> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(logger);
        _registry = registry;
        _catalog = catalog;
        _logger = logger;
    }

    public override void Configure()
    {
        Get(LocalApiRoutes.Runtimes.Search);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder
                               .Produces<RuntimeSearchResponse>()
                               .ProducesProblemDetails(StatusCodes.Status400BadRequest));
    }

    public override async Task HandleAsync(RuntimeSearchRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var query = req.Q?.Trim() ?? string.Empty;
        var sections = await Task.WhenAll(_registry.All
                                                   .Where(static runtime => runtime.TryGet<IRuntimeArtifacts>(out _))
                                                   .Select(runtime => SectionAsync(runtime, query, ct)));
        var seed = await _catalog.GetCatalogAsync(ct);
        await Send.OkAsync(new RuntimeSearchResponse
        {
            Sections = sections,
            Catalog = [.. MergeCatalog(seed.Document).Where(card => Matches(card, query))]
        }, ct);
    }

    private async Task<RuntimeSearchSectionResponse> SectionAsync(RuntimeHandle runtime, string query, CancellationToken ct)
    {
        var setup = await RuntimeEndpointSupport.ReadSetupAsync(runtime, _logger, ct);
        IReadOnlyList<RuntimeSearchHitResponse> hits = [];
        string? searchError = null;
        if (setup?.State != RuntimeSetupState.Unsupported)
        {
            try
            {
                hits = [.. (await runtime.Get<IRuntimeArtifacts>().SearchAsync(query, ct)).Hits.Select(static hit => hit.ToResponse())];
            }
            catch (Exception exception) when (exception is HttpRequestException or HuggingFaceDownloadException or TimeoutException
                                              || (exception is OperationCanceledException && !ct.IsCancellationRequested))
            {
                _logger.LogWarning(exception, "The {RuntimeId} search could not reach Hugging Face.", runtime.RuntimeId);
                searchError = SearchUnreachable;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Any other failure empties only this runtime's section, as an unreachable Hub does.
                _logger.LogWarning(exception, "The {RuntimeId} search failed.", runtime.RuntimeId);
                searchError = $"The {runtime.Descriptor.DisplayName} search failed. Try again.";
            }
        }

        return new RuntimeSearchSectionResponse
        {
            RuntimeId = runtime.RuntimeId,
            DisplayName = runtime.Descriptor.DisplayName,
            Formats = runtime.Descriptor.Formats,
            State = setup?.State,
            Reason = setup?.Reason,
            Hits = hits,
            SearchError = searchError
        };
    }

    private static IEnumerable<RuntimeCatalogModelResponse> MergeCatalog(ModelCatalogDocument seed)
    {
        var joined = new HashSet<VllmCatalogEntry>();
        foreach (var model in seed.Models)
        {
            var vllm = VllmCatalog.Entries.FirstOrDefault(entry => string.Equals(entry.CatalogModelId, model.Id, StringComparison.Ordinal));
            if (vllm is not null)
            {
                joined.Add(vllm);
            }

            yield return new RuntimeCatalogModelResponse
            {
                CatalogModelId = model.Id,
                DisplayName = model.DisplayName,
                Publisher = model.Publisher,
                License = model.License,
                Gguf = new RuntimeCatalogGgufResponse
                {
                    Repo = model.GgufRepo,
                    Tested = model.Tested,
                    TestedQuant = model.TestedQuant,
                    TestedSizeBytes = model.TestedSizeBytes,
                    TestedArtifactKey = string.IsNullOrWhiteSpace(model.TestedQuant) ? null : GgufModelName.Format(model.GgufRepo, model.TestedQuant)
                },
                Vllm = vllm is null ? null : ToCard(vllm)
            };
        }

        foreach (var entry in VllmCatalog.Entries.Where(entry => !joined.Contains(entry)))
        {
            yield return new RuntimeCatalogModelResponse
            {
                CatalogModelId = entry.CatalogModelId,
                DisplayName = entry.DisplayName,
                License = entry.License,
                Vllm = ToCard(entry)
            };
        }
    }

    private static RuntimeCatalogVllmResponse ToCard(VllmCatalogEntry entry) =>
        new()
        {
            ArtifactKey = entry.Id,
            CatalogModelId = entry.CatalogModelId,
            DisplayName = entry.DisplayName,
            Repo = entry.Repo,
            ApproxDownloadBytes = entry.ApproxDownloadBytes,
            GpuMemoryGiB = entry.GpuMemoryGiB,
            MinComputeCapability = entry.MinComputeCapability.ToString(2)
        };

    private static bool Matches(RuntimeCatalogModelResponse card, string query) =>
        query.Length == 0
        || new[]
            {
                card.CatalogModelId,
                card.DisplayName,
                card.Publisher,
                card.Gguf?.Repo,
                card.Vllm?.Repo,
                card.Vllm?.DisplayName
            }
            .Any(text => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
}
