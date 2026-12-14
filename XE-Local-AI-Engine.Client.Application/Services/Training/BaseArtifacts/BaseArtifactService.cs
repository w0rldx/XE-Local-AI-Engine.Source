namespace XE_Local_AI_Engine.Client.Services.Training.BaseArtifacts;

using System.Globalization;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.ModelLab;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>
///     Default <see cref="IBaseArtifactService" />. Resolves the operator-selected checkpoint repository, preflights
///     disk, records the artifact, and hands the transfer to <see cref="BaseArtifactDownloadCoordinator" />.
/// </summary>
internal sealed class BaseArtifactService : IBaseArtifactService
{
    /// <summary>Headroom demanded on top of the manifest's own reported size.</summary>
    /// <remarks>
    ///     A checkpoint that exactly fills the volume leaves nothing for the frozen dataset copy, the run's work
    ///     directory, or the export — all of which land on the same disk immediately afterwards.
    /// </remarks>
    internal const long DiskHeadroomBytes = 10L * 1024 * 1024 * 1024;

    private const string NotFoundMessage = "The base artifact was not found.";

    private readonly IBaseCheckpointStore _checkpointStore;
    private readonly BaseArtifactDownloadCoordinator _coordinator;
    private readonly INodeDataDirectory _dataDirectory;
    private readonly IModelLabActiveJob _labJob;
    private readonly IFreeSpaceProbe _freeSpaceProbe;
    private readonly ITrainingBaseArtifactStore _store;
    private readonly TimeProvider _timeProvider;

    public BaseArtifactService(ITrainingBaseArtifactStore store,
        IBaseCheckpointStore checkpointStore,
        BaseArtifactDownloadCoordinator coordinator,
        IFreeSpaceProbe freeSpaceProbe,
        INodeDataDirectory dataDirectory,
        IModelLabActiveJob labJob,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(checkpointStore);
        ArgumentNullException.ThrowIfNull(labJob);
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(freeSpaceProbe);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _checkpointStore = checkpointStore;
        _coordinator = coordinator;
        _dataDirectory = dataDirectory;
        _labJob = labJob;
        _freeSpaceProbe = freeSpaceProbe;
        _store = store;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async Task<BaseArtifactView> StartDownloadAsync(string repoId, string? revision, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);

        BaseCheckpointManifest manifest;
        try
        {
            manifest = await _checkpointStore.ResolveAsync(repoId.Trim(), revision?.Trim(), ct);
        }
        catch (BaseCheckpointNotTrainableException exception)
        {
            throw new BaseArtifactRejectedException(exception.Message, exception);
        }

        EnsureDiskSpace(manifest.TotalBytes);

        var record = await _store.StartDownloadAsync(manifest.RepoId, manifest.Revision, ct);
        if (record.Status != TrainingBaseArtifactStatus.Downloading)
        {
            // Already Ready: hand back what exists rather than re-downloading tens of gigabytes.
            return ToView(record);
        }

        var license = new BaseArtifactLicenseView(manifest.RepoId, manifest.License, manifest.IsGated, _timeProvider.GetUtcNow());
        _coordinator.Start(record.Id, record.Version, manifest, license);
        return ToView(record);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BaseArtifactView>> ListAsync(CancellationToken ct)
    {
        var records = await _store.ListAsync(ct);
        return records.Select(ToView).ToArray();
    }

    /// <inheritdoc />
    public async Task<BaseArtifactView> GetAsync(Guid artifactId, CancellationToken ct) =>
        ToView(await GetRecordAsync(artifactId, ct));

    /// <inheritdoc />
    public async Task<BaseArtifactLicenseView?> GetLicenseAsync(Guid artifactId, CancellationToken ct) =>
        BaseArtifactManifest.DeserializeLicense((await GetRecordAsync(artifactId, ct)).LicenseJson);

    /// <inheritdoc />
    public Task<bool> CancelAsync(Guid artifactId)
    {
        return _coordinator.CancelAsync(artifactId);
    }

    /// <inheritdoc />
    public async Task<BaseArtifactDeleteOutcome> DeleteAsync(Guid artifactId, CancellationToken ct)
    {
        var record = await GetRecordAsync(artifactId, ct);

        // Refuse while the transfer is live: deleting the directory under the writer would leave half-written shards
        // that the next attempt would happily resume from. Run references arrive with the run module.
        if (record.Status == TrainingBaseArtifactStatus.Downloading || _coordinator.IsDownloading(artifactId))
        {
            return BaseArtifactDeleteOutcome.Downloading;
        }

        // Held through the directory delete: a Model Lab start on this checkpoint is refused from here, so none publishes after the guards below.
        using var claim = _labJob.ClaimForDelete(artifactId);

        // An idle warm worker holds the weights open: it goes first. One running a job stays, and one not seen to exit may still read them.
        switch (await _labJob.EvictIdleWorkerAsync(artifactId, ct))
        {
            case ModelLabEjectOutcome.Busy:
                return BaseArtifactDeleteOutcome.InUseByExperiment;
            case ModelLabEjectOutcome.NotConfirmed:
                return BaseArtifactDeleteOutcome.WorkerNotConfirmed;
            default:
                break;
        }

        if (_labJob.ActiveBaseArtifactId == artifactId)
        {
            return BaseArtifactDeleteOutcome.InUseByExperiment;
        }

        var deleted = await _store.DeleteAsync(artifactId, record.Version, ct);
        if (!deleted)
        {
            throw new TrainingNotFoundException(NotFoundMessage);
        }

        // The row is the record of truth; a directory that survives is wasted disk, not a phantom artifact, so cleanup
        // failure must not fail the delete the operator already saw succeed.
        BestEffortFile.TryDeleteDirectory(BaseArtifactManifest.ResolveDirectory(_dataDirectory, artifactId));
        return BaseArtifactDeleteOutcome.Deleted;
    }

    private async Task<TrainingBaseArtifactRecord> GetRecordAsync(Guid artifactId, CancellationToken ct) =>
        await _store.GetAsync(artifactId, ct) ?? throw new TrainingNotFoundException(NotFoundMessage);

    private void EnsureDiskSpace(long requiredBytes)
    {
        var root = _dataDirectory.Root;
        var available = _freeSpaceProbe.GetAvailableFreeBytes(root);
        if (available >= requiredBytes + DiskHeadroomBytes)
        {
            return;
        }

        throw new BaseArtifactRejectedException($"The base checkpoint needs {FormatGigabytes(requiredBytes + DiskHeadroomBytes)} of free space but only {FormatGigabytes(available)} is available.");
    }

    private BaseArtifactView ToView(TrainingBaseArtifactRecord record)
    {
        return new BaseArtifactView
        {
            Id = record.Id,
            RepoId = record.RepoId,
            Revision = record.Revision,
            Status = record.Status.ToString(),
            TotalBytes = record.TotalBytes,
            Files = BaseArtifactManifest.DeserializeFiles(_dataDirectory, record),
            License = BaseArtifactManifest.DeserializeLicense(record.LicenseJson),
            ErrorMessage = record.ErrorMessage,
            Version = record.Version,
            CreatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(record.CreatedAtUtc),
            UpdatedAtUtc = DateTimeOffset.FromUnixTimeMilliseconds(record.UpdatedAtUtc),
            Progress = _coordinator.GetProgress(record.Id)
        };
    }

    internal static string FormatGigabytes(long bytes)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1024 * 1024 * 1024):0.#} GiB");
    }
}
