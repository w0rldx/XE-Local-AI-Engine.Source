namespace XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using static VllmActionRefusal;

/// <summary>
///     The custom-model endpoints' door onto the Hub search, the inspector and the store. An add is bound to the inspect the
///     operator confirmed: one canonical repo, one commit, one manifest digest and one byte count.
/// </summary>
/// <remarks>An endpoint may not take a provider contract itself (the endpoint-dependency rule), so the search goes through here.</remarks>
public sealed class VllmCustomModelFacade
{
    public const int MaxSearchResults = 30;

    private readonly ISafetensorsRepoDiscovery _discovery;
    private readonly VllmCustomModelInspector _inspector;
    private readonly VllmModelStore _models;

    public VllmCustomModelFacade(ISafetensorsRepoDiscovery discovery, VllmCustomModelInspector inspector, VllmModelStore models)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(inspector);
        ArgumentNullException.ThrowIfNull(models);
        _discovery = discovery;
        _inspector = inspector;
        _models = models;
    }

    /// <summary>Public text-generation safetensors repos matching <paramref name="text" />, the trending ones without it.</summary>
    /// <param name="sort"><c>trending</c> (the default for any other value), <c>downloads</c>, <c>likes</c> or <c>lastModified</c>.</param>
    /// <param name="limit">Clamped to 1–30.</param>
    public async Task<IReadOnlyList<VllmCustomModelSearchHit>> SearchAsync(string? text, string? sort, int limit, CancellationToken ct)
    {
        var repos = await _discovery.SearchAsync(new SafetensorsSearchQuery
        {
            SearchText = string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
            Limit = Math.Clamp(limit, min: 1, MaxSearchResults),
            Sort = sort?.Trim().ToUpperInvariant() switch
            {
                "DOWNLOADS" => SafetensorsSearchSort.Downloads,
                "LIKES" => SafetensorsSearchSort.Likes,
                "LASTMODIFIED" => SafetensorsSearchSort.LastModified,
                _ => SafetensorsSearchSort.Trending
            }
        }, ct);
        return
        [
            .. repos.Select(static repo => new VllmCustomModelSearchHit
            {
                RepoId = repo.RepoId,
                Downloads = repo.Downloads,
                Likes = repo.Likes,
                LastModified = repo.LastModified,
                IsGated = repo.IsGated,
                License = repo.License,
                IsTrustedPublisher = repo.IsTrustedPublisher
            })
        ];
    }

    /// <summary>Inspects the repo at the commit its default branch points at now, and names the row to use when it is already added or in the catalog.</summary>
    public async Task<VllmCustomModelInspection> InspectAsync(string repoId, CancellationToken ct)
    {
        var report = await _inspector.InspectAsync(repoId, revision: null, ct);
        return new VllmCustomModelInspection
        {
            Report = report,
            AlreadyAddedId = VllmCustomModelDefinition.IsValidRepo(report.RepoId)
                             && _models.FindEntry(VllmCustomModelDefinition.DeriveId(report.RepoId)) is { } added && SameRepo(added.Repo, report.RepoId)
                ? added.Id
                : null,
            InCatalogId = VllmCatalog.Entries.FirstOrDefault(entry => SameRepo(entry.Repo, report.RepoId))?.Id
        };
    }

    /// <summary>
    ///     Inspects again at the confirmed commit (no branch resolve; every small file read and hashed again) and adds the model
    ///     only when nothing refuses it and its digest and byte count are the confirmed ones.
    /// </summary>
    /// <returns>The store's outcome (<c>Started</c>, maybe with a warning), or <c>Refused</c> when the add does not match its inspect.</returns>
    public async Task<VllmActionResult> AddAsync(VllmCustomModelAddition addition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(addition);
        using var use = _models.AcquireForConfirmation();
        if (use is null)
        {
            return Refused(VllmActionOutcome.Busy, "The vLLM runtime is changing or blocked. Check the selected version.");
        }

        var report = await _inspector.InspectAsync(addition.RepoId, addition.Revision, ct);
        if (report.Refusals.Count > 0)
        {
            return Refused(VllmActionOutcome.Refused, report.Refusals[0].Message);
        }

        if (report.Definition is not { } definition || !string.Equals(report.ConfirmationDigest, addition.ManifestDigest, StringComparison.Ordinal))
        {
            return Refused(VllmActionOutcome.Refused, "The repository, GPU or vLLM profile changed. Inspect it again.");
        }

        if (report.DownloadBytes != addition.ConfirmedDownloadBytes)
        {
            return Refused(VllmActionOutcome.Refused, $"The download is {report.DownloadBytes} bytes, not the size you confirmed. Inspect it again.");
        }

        if (!report.IsTrustedPublisher && !addition.ConfirmUnverifiedPublisher)
        {
            return Refused(VllmActionOutcome.Refused, "This publisher is not on the trusted list. Confirm that you reviewed the repo, then add it.");
        }

        return await _models.AddCustomAsync(definition, addition.Overrides, ct);
    }

    /// <summary>Replaces an added model's launch settings; a catalog model's are fixed.</summary>
    /// <exception cref="ArgumentException"><paramref name="modelId" /> is not a known model id.</exception>
    public Task<VllmActionResult> UpdateAsync(string modelId, VllmModelStore.CustomOverrides overrides, CancellationToken ct) =>
        VllmCustomModelDefinition.IsCustomId(modelId)
            ? _models.UpdateCustomOverridesAsync(modelId, overrides, ct)
            : Task.FromResult(Refused(VllmActionOutcome.Refused, "A catalog model's settings are fixed; only an added model's can be edited."));

    private static bool SameRepo(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
