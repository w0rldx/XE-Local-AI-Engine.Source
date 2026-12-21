namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.ModelFit.Catalog;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The models of every runtime with their state, the "Tested configuration" and "Verified on this node" badges, and what Direct inference offers.</summary>
/// <remarks>
///     Each runtime lists in isolation: one that fails names its error under <see cref="RuntimeModelListResponse.Runtimes" /> and the others
///     still list. Verification and Direct inference are read for downloaded models only.
/// </remarks>
public sealed class ListRuntimeModelsEndpoint : EndpointWithoutRequest<RuntimeModelListResponse>
{
    private readonly IModelCatalogProvider _catalog;
    private readonly ILogger<ListRuntimeModelsEndpoint> _logger;
    private readonly InferenceRuntimeRegistry _registry;

    public ListRuntimeModelsEndpoint(InferenceRuntimeRegistry registry, IModelCatalogProvider catalog, ILogger<ListRuntimeModelsEndpoint> logger)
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
        Get(LocalApiRoutes.Runtimes.Models);
        Policies(NodeAuthorizationPolicies.Operator);
        Description(builder => builder.Produces<RuntimeModelListResponse>());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var seed = await _catalog.GetCatalogAsync(ct);
        var testedGgufKeys = seed.Document.Models
                                 .Where(static model => model.Tested && !string.IsNullOrWhiteSpace(model.TestedQuant))
                                 .Select(static model => GgufModelName.Format(model.GgufRepo, model.TestedQuant!))
                                 .ToHashSet(StringComparer.Ordinal);
        // One installed-GGUF listing answers every row's Direct inference capabilities; one registry manifest and one verification document read answer every llama badge.
        using var ggufListing = GgufInstalledListingScope.Begin();
        // Every runtime and row is read at once, so a slow facet read does not add up per row.
        var pending = new List<Task<RuntimeListing>>();
        foreach (var runtime in _registry.All)
        {
            if (runtime.TryGet<IRuntimeArtifacts>(out var artifacts))
            {
                pending.Add(ListAsync(runtime, artifacts, testedGgufKeys, ct));
            }
        }

        var listings = await Task.WhenAll(pending);

        await Send.OkAsync(new RuntimeModelListResponse
        {
            LocalPreparations =
            [
                .. listings.SelectMany(static listing => listing.LocalPreparations).Select(static item => new RuntimeLocalPreparationResponse
                {
                    RuntimeId = item.RuntimeId,
                    ArtifactKey = item.ArtifactKey,
                    SourceArtifactKey = item.SourceArtifactKey,
                    SourceSha256 = item.SourceSha256,
                    DerivedBytes = item.DerivedBytes,
                    RequiredFreeBytes = item.RequiredFreeBytes,
                    ReclaimableBytes = item.ReclaimableBytes,
                    Registrations = item.Registrations,
                    Prepared = item.Prepared,
                    ManifestDigest = item.ManifestDigest,
                    RemovalConfirmation = item.RemovalConfirmation
                })
            ],
            Models = [.. listings.SelectMany(static listing => listing.Models)],
            Runtimes = [.. listings.Select(static listing => listing.Problems)]
        }, ct);
    }

    private async Task<RuntimeListing> ListAsync(RuntimeHandle runtime, IRuntimeArtifacts artifacts, HashSet<string> testedGgufKeys, CancellationToken ct)
    {
        try
        {
            var list = await artifacts.ListAsync(ct);
            return new RuntimeListing
            {
                LocalPreparations = list.LocalPreparations,
                Models = await Task.WhenAll(list.Models.Select(row => ToResponseAsync(runtime, row, testedGgufKeys, ct))),
                Problems = new RuntimeListProblemsResponse
                {
                    RuntimeId = runtime.RuntimeId,
                    RecordsError = list.RecordsError,
                    UnrecordedDirectories = list.UnrecordedDirectories
                }
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Runtime {RuntimeId} could not list its models.", runtime.RuntimeId);
            return new RuntimeListing
            {
                Models = [],
                Problems = new RuntimeListProblemsResponse
                {
                    RuntimeId = runtime.RuntimeId,
                    ListError = $"The {runtime.Descriptor.DisplayName} models could not be listed.",
                    UnrecordedDirectories = []
                }
            };
        }
    }

    private static async Task<RuntimeModelResponse> ToResponseAsync(RuntimeHandle runtime, RuntimeModelRow row, HashSet<string> testedGgufKeys, CancellationToken ct)
    {
        var downloaded = row.State == RuntimeArtifactState.Downloaded;
        return new RuntimeModelResponse
        {
            RoutingModelId = RuntimeModelId.Format(runtime.RuntimeId, row.ArtifactKey),
            RuntimeId = runtime.RuntimeId,
            ArtifactKey = row.ArtifactKey,
            DisplayName = row.DisplayName,
            State = row.State,
            CatalogModelId = row.CatalogModelId,
            DownloadedBytes = row.DownloadedBytes,
            TotalBytes = row.TotalBytes,
            LastFailure = row.LastFailure,
            // A vLLM row naming a curated model is a catalog row; a GGUF is tested when it is a curated model's tested quant.
            Tested = runtime.RuntimeId switch
            {
                RuntimeIds.Vllm => row.CatalogModelId is not null,
                RuntimeIds.LlamaCpp => testedGgufKeys.Contains(row.ArtifactKey),
                RuntimeIds.Strata => downloaded,
                _ => false
            },
            Verification = downloaded && runtime.TryGet<IRuntimeVerification>(out var verification)
                ? (await verification.GetAsync(row.ArtifactKey, ct)).ToResponse()
                : null,
            DirectInference = downloaded && runtime.TryGet<IRuntimeDirectInference>(out var directInference)
                ? (await directInference.GetCapabilitiesAsync(row.ArtifactKey, ct)).ToResponse()
                : null
        };
    }

    private sealed class RuntimeListing
    {
        public IReadOnlyList<RuntimeLocalPreparation> LocalPreparations { get; init; } = [];
        public required IReadOnlyList<RuntimeModelResponse> Models { get; init; }

        public required RuntimeListProblemsResponse Problems { get; init; }
    }
}
