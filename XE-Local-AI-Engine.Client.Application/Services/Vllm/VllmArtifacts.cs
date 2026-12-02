namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     The managed vLLM runtime's artifacts facet: Hub search and inspect through <see cref="VllmCustomModelFacade" />, the add of a
///     curated or searched model (which starts its download), download retry and the installed rows of <see cref="VllmModelStore" />.
/// </summary>
/// <remarks>
///     A curated add names only the catalog model id and downloads what the trusted catalog entry pins; a searched add is bound to
///     its inspect. A retry is key-only: the record carries the catalog pin or the added model's definition and manifest.
/// </remarks>
public sealed class VllmArtifacts : IRuntimeArtifacts
{
    private const double BytesPerGiB = 1024d * 1024 * 1024;

    private readonly VllmCustomModelFacade _custom;
    private readonly VllmModelStore _models;

    public VllmArtifacts(VllmCustomModelFacade custom, VllmModelStore models)
    {
        ArgumentNullException.ThrowIfNull(custom);
        ArgumentNullException.ThrowIfNull(models);
        _custom = custom;
        _models = models;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    /// <inheritdoc />
    /// <remarks>A catalog entry's repo is servable through its curated row; any other repo needs an inspect.</remarks>
    public async Task<RuntimeSearchResult> SearchAsync(string query, CancellationToken ct)
    {
        var hits = await _custom.SearchAsync(query, sort: null, VllmCustomModelFacade.MaxSearchResults, ct);
        var catalogRepos = _models.GetStatus().Rows.Where(static row => row.Custom is null).Select(static row => row.Entry.Repo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new RuntimeSearchResult
        {
            Hits =
            [
                .. hits.Select(hit => new RuntimeSearchHit
                {
                    Repo = hit.RepoId,
                    Downloads = hit.Downloads,
                    Likes = hit.Likes,
                    LastModified = hit.LastModified,
                    IsGated = hit.IsGated,
                    License = hit.License,
                    IsTrustedPublisher = hit.IsTrustedPublisher,
                    Compatibility = catalogRepos.Contains(hit.RepoId) ? RuntimeArtifactCompatibility.Servable : RuntimeArtifactCompatibility.InspectionRequired,
                    CompatibilityReasons = []
                })
            ]
        };
    }

    /// <inheritdoc />
    /// <remarks>Metadata only: small files are read and hashed, weights never. A catalog repo is refused here and names its curated model.</remarks>
    public async Task<RuntimeInspection> InspectAsync(RuntimeInspectRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var inspection = await _custom.InspectAsync(request.Repo, ct);
        var report = inspection.Report;
        var definition = report.Definition;
        return new RuntimeInspection
        {
            Repo = report.RepoId,
            Revision = report.Revision,
            License = report.License,
            IsGated = report.IsGated,
            IsTrustedPublisher = report.IsTrustedPublisher,
            ManifestDigest = definition?.ManifestDigest,
            Variants = definition is null
                ? []
                :
                [
                    new RuntimeArtifactVariant
                    {
                        Id = definition.Id,
                        Label = definition.Quantization,
                        SizeBytes = report.DownloadBytes,
                        Recommended = true,
                        // The inspect refuses a model this GPU cannot hold, so an accepted definition fits at its auto-fit settings.
                        Fit = new RuntimeFitEstimate
                        {
                            Verdict = RuntimeFitVerdict.Fits,
                            EstimatedBytes = (long)Math.Ceiling(definition.GpuMemoryGiB * BytesPerGiB),
                            AvailableBytes = (long)Math.Floor(report.GpuTotalMiB * 1024d * 1024 * VllmGpuMemoryUtilization.Maximum),
                            ContextTokens = definition.MaxModelLen
                        }
                    }
                ],
            HasProjector = false,
            Refusals = [.. report.Refusals.Select(Issue)],
            Warnings = [.. report.Warnings.Select(Issue)],
            DetectedCapabilities = definition?.Capabilities ?? [],
            AlreadyAddedRoutingId = inspection.AlreadyAddedId is { } added ? RuntimeModelId.Format(RuntimeIds.Vllm, added) : null,
            CatalogModelId = _models.FindEntry(inspection.InCatalogId)?.CatalogModelId
        };
    }

    /// <inheritdoc />
    /// <remarks>
    ///     A curated row with no record downloads its trusted catalog entry; a searched model is inspected again at the confirmed commit
    ///     and added only when its digest and size are the confirmed ones. A repeated add is refused without a second transfer.
    /// </remarks>
    public async Task<RuntimeAddResult> AddAsync(RuntimeAddRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Role == RuntimeArtifactRole.Embedding)
        {
            return Refused("vLLM serves chat models only on this node.");
        }

        if ((request.CatalogModelId is null) == (request.Repo is null))
        {
            return Refused("Name exactly one of a curated model and a searched repo.");
        }

        if (request.CatalogModelId is { } catalogModelId)
        {
            return await AddCuratedAsync(catalogModelId, ct);
        }

        if (request is not { Revision: { } revision, ManifestDigest: { } digest, ConfirmedDownloadBytes: { } bytes } || !VllmCustomModelDefinition.IsValidRepo(request.Repo))
        {
            return Refused("A searched model's add needs the repo, commit, manifest digest and size its inspect reported.");
        }

        var result = await _custom.AddAsync(new VllmCustomModelAddition
        {
            RepoId = request.Repo!,
            Revision = revision,
            ManifestDigest = digest,
            ConfirmedDownloadBytes = bytes,
            ConfirmUnverifiedPublisher = request.ConfirmUnverifiedPublisher
        }, ct);
        return Added(result, VllmCustomModelDefinition.DeriveId(request.Repo!));
    }

    /// <inheritdoc />
    /// <remarks>Resumes or retries a recorded model's download from its record; a model never added is refused, an added one ends <c>Completed</c>.</remarks>
    public async Task<RuntimeActionResult> DownloadAsync(string artifactKey, CancellationToken ct)
    {
        if (RowOf(artifactKey) is not { } row)
        {
            return Result(RuntimeActionOutcome.NotFound, "This vLLM model is not on this node.");
        }

        return row.State == VllmModelRowState.NotDownloaded
            ? Result(RuntimeActionOutcome.Refused, "Add the model first.")
            : VllmManagement.ToRuntimeResult(await _models.StartDownloadAsync(row.Entry.Id, ct));
    }

    /// <inheritdoc />
    /// <remarks>The vLLM store has no cancel: a transfer runs to its end or failure, and a stopped one resumes.</remarks>
    public Task<RuntimeActionResult> CancelDownloadAsync(string artifactKey, CancellationToken ct) =>
        Task.FromResult(Result(RuntimeActionOutcome.Unsupported, "A vLLM download cannot be cancelled. It resumes from where it stopped."));

    /// <inheritdoc />
    /// <remarks>Recorded models only; a catalog row never downloaded is offered by search. A superseded pin is listed invalid with its reason.</remarks>
    public Task<RuntimeModelList> ListAsync(CancellationToken ct)
    {
        var status = _models.GetStatus();
        return Task.FromResult(new RuntimeModelList
        {
            Models = [.. status.Rows.Where(static row => row.State != VllmModelRowState.NotDownloaded).Select(ToRow)],
            RecordsError = status.RecordsError,
            UnrecordedDirectories = status.UnrecordedDirectories
        });
    }

    private async Task<RuntimeAddResult> AddCuratedAsync(string catalogModelId, CancellationToken ct)
    {
        var row = _models.GetStatus().Rows.FirstOrDefault(row => row.Custom is null && string.Equals(row.Entry.CatalogModelId, catalogModelId, StringComparison.Ordinal));
        if (row is null)
        {
            return new RuntimeAddResult
            {
                Outcome = RuntimeActionOutcome.NotFound,
                Message = "No curated vLLM model has this id."
            };
        }

        return row.State == VllmModelRowState.NotDownloaded
            ? Added(await _models.StartDownloadAsync(row.Entry.Id, ct), row.Entry.Id)
            : Refused("This model is already added; use its row.");
    }

    private VllmModelRow? RowOf(string artifactKey) =>
        _models.GetStatus().Rows.FirstOrDefault(row => string.Equals(row.Entry.Id, artifactKey, StringComparison.Ordinal));

    private static RuntimeModelRow ToRow(VllmModelRow row) =>
        new()
        {
            ArtifactKey = row.Entry.Id,
            DisplayName = row.Entry.DisplayName,
            State = row.State switch
            {
                VllmModelRowState.Downloading => RuntimeArtifactState.Downloading,
                VllmModelRowState.Interrupted => RuntimeArtifactState.Interrupted,
                VllmModelRowState.Downloaded => RuntimeArtifactState.Downloaded,
                VllmModelRowState.Deleting => RuntimeArtifactState.Deleting,
                VllmModelRowState.Missing => RuntimeArtifactState.Missing,
                _ => RuntimeArtifactState.Invalid
            },
            CatalogModelId = row.Entry.CatalogModelId,
            DownloadedBytes = row.DownloadedBytes,
            TotalBytes = row.TotalBytes,
            LastFailure = row.State == VllmModelRowState.Superseded
                ? row.LastFailure ?? "This build's catalog pins another revision of this model. Delete it, then add the model again."
                : row.LastFailure
        };

    private static RuntimeAddResult Added(VllmActionResult result, string modelId) =>
        new()
        {
            Outcome = (RuntimeActionOutcome)result.Outcome,
            Message = result.Message,
            RoutingModelId = result.Outcome == VllmActionOutcome.Started ? RuntimeModelId.Format(RuntimeIds.Vllm, modelId) : null
        };

    private static RuntimeAddResult Refused(string message) =>
        new()
        {
            Outcome = RuntimeActionOutcome.Refused,
            Message = message
        };

    private static RuntimeActionResult Result(RuntimeActionOutcome outcome, string message) =>
        new()
        {
            Outcome = outcome,
            Message = message
        };

    private static RuntimeInspectionIssue Issue(VllmCustomModelReport.Issue issue) =>
        new()
        {
            Code = issue.Code.ToString(),
            Message = issue.Message
        };
}
