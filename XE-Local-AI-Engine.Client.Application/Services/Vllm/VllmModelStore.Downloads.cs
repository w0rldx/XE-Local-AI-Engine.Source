namespace XE_Local_AI_Engine.Client.Services.Vllm;

using System.Globalization;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using static VllmActionRefusal;

// The staged, hashed download of a catalog model: the request-time checks under the model lock, then the detached transfer.
public sealed partial class VllmModelStore
{
    /// <summary>
    ///     Checks the platform, the GPU's compute capability, the pinned manifest and the free disk, records the model
    ///     <c>Downloading</c>, and starts the staged download detached; a downloaded model completes at once.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="modelId" /> is not a catalog id.</exception>
    public async Task<VllmActionResult> StartDownloadAsync(string modelId, CancellationToken ct)
    {
        var entry = FindEntry(modelId) ?? throw new ArgumentException("Not a vLLM catalog model.", nameof(modelId));
        if (await RecordsRefusalAsync(ct) is { } refused)
        {
            return refused;
        }

        if (VllmLaunchIdentity.UnsupportedReason(entry, await RefreshGpuAsync(ct)) is { } unsupported)
        {
            return Refused(VllmActionOutcome.Unsupported, unsupported);
        }

        IDisposable? modelLock = null;
        try
        {
            // The one place the root is created, and only for a fresh store: with records, a missing root is an offline volume,
            // and a download into a replacement on the mount point would vanish under the remount.
            if (!Directory.Exists(_layout.Root))
            {
                if (RecordsSnapshot().Count > 0)
                {
                    return Refused(VllmActionOutcome.Failed, ModelsOffline);
                }

                _ = Directory.CreateDirectory(_layout.Root);
            }

            modelLock = await AcquireModelLockOrNullAsync(entry.Id, TimeSpan.Zero, ct);
            if (modelLock is null)
            {
                return Refused(VllmActionOutcome.Busy, "A download, verification or delete of this model is already running.");
            }

            var prepared = await PrepareDownloadAsync(entry, ct);
            if (prepared.Manifest is not { } manifest)
            {
                return prepared.Refusal ?? new VllmActionResult
                {
                    Outcome = VllmActionOutcome.Completed
                };
            }

            // The in-flight entry owns the lock from here; the detached task releases it when the transfer ends.
            var download = new InFlightDownload(manifest.TotalBytes, modelLock);
            modelLock = null;
            _inFlight[entry.Id] = download;
            download.Task = Task.Run(() => RunDownloadAsync(entry, manifest, prepared.Owner, download), CancellationToken.None);
            return new VllmActionResult
            {
                Outcome = VllmActionOutcome.Started
            };
        }
        catch (Exception exception) when (exception is BaseCheckpointNotTrainableException or HuggingFaceDownloadException or VllmModelRefusedException)
        {
            return Refused(VllmActionOutcome.Failed, exception.Message);
        }
        catch (HttpRequestException)
        {
            return Refused(VllmActionOutcome.Failed, "Hugging Face could not be reached. Check the network connection and try again.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Starting the vLLM model download for {ModelId} failed.", entry.Id);
            return Refused(VllmActionOutcome.Failed, "The vLLM model directory or records could not be written.");
        }
        finally
        {
            modelLock?.Dispose();
        }
    }

    private static string FormatGigabytes(long bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, bytes) / (double)(1024 * 1024 * 1024):0.#} GiB");

    /// <summary>The request-time checks under the model lock: the manifest to download, a refusal, or neither when the model is already downloaded.</summary>
    private async Task<PreparedDownload> PrepareDownloadAsync(VllmCatalogEntry entry, CancellationToken ct)
    {
        var record = RecordOf(entry.Id);

        // Refused rather than replaced: the old revision's delete validates its own path, and only then the new pin downloads.
        if (record is not null && VllmModelLayout.IsSuperseded(entry, record))
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed, SupersededOnDisk)
            };
        }

        if (record?.State == VllmModelState.Downloaded)
        {
            return new PreparedDownload();
        }

        if (record?.State == VllmModelState.Deleting)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Busy, "This model is being deleted.")
            };
        }

        _layout.EnsureSafeTree(entry);
        if (Directory.Exists(_layout.ModelDirectory(entry)))
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed,
                    $"{_layout.RelativeToModels(_layout.ModelDirectory(entry))} is not recorded by this node, so the download did not start. {ForeignDirectoryRemedy}")
            };
        }

        // Only a staging this record wrote is resumed: the download deletes files in it, so an unowned one is never touched.
        // Rechecked here, under the shared path's lock, since another node may have published or staged it meanwhile.
        var partial = _layout.PartialDirectory(entry);
        var owned = record is { State: VllmModelState.Downloading }
                    && string.Equals(record.Repo, entry.Repo, StringComparison.Ordinal)
                    && string.Equals(record.Revision, entry.Revision, StringComparison.Ordinal);
        if (Directory.Exists(partial) && !(owned && await VllmModelLayout.IsMarkedByAsync(partial, record!, ct)))
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed,
                    $"{_layout.RelativeToModels(partial)} is not recorded by this node, so the download did not start. {ForeignDirectoryRemedy}")
            };
        }

        var manifest = await _checkpoints.ResolveAsync(entry.Repo, entry.Revision, includeServingFiles: true, ct);
        if (VllmModelArtifacts.ManifestRefusal(entry, manifest) is { } invalid)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed, invalid)
            };
        }

        // The downloader's own count: a shard interrupted mid-transfer sits in its .part, already on disk.
        var remaining = manifest.TotalBytes - await _checkpoints.GetStagedBytesAsync(manifest, partial, ct);
        var available = _freeSpace.GetAvailableFreeBytes(_layout.Root);
        if (available < remaining)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.InsufficientDisk,
                    $"The download needs {FormatGigabytes(remaining)} free; only {FormatGigabytes(available)} is available.")
            };
        }

        var owner = (owned ? record!.OwnerToken : null) ?? Guid.NewGuid().ToString("N");
        await WriteRecordAsync(entry.Id,
            new VllmModelRecord
            {
                Id = entry.Id,
                Repo = entry.Repo,
                Revision = entry.Revision,
                State = VllmModelState.Downloading,
                OwnerToken = owner
            },
            ct);
        return new PreparedDownload
        {
            Manifest = manifest,
            Owner = owner
        };
    }

    private async Task RunDownloadAsync(VllmCatalogEntry entry, BaseCheckpointManifest manifest, string owner, InFlightDownload download)
    {
        var ct = _shutdown.Token;
        try
        {
            var partial = _layout.PartialDirectory(entry);

            // Checked before the create as well: creating under a linked repo directory would land outside the root.
            _layout.EnsureSafeTree(entry);
            _ = Directory.CreateDirectory(partial);
            _layout.EnsureSafeTree(entry);

            // Binds the staging, and the tree it publishes as, to this record.
            await File.WriteAllTextAsync(_layout.OwnerMarker(entry), owner, ct);

            // A leftover without a published hash cannot be checked against the manifest: refetch it (they are the small files).
            foreach (var file in manifest.Files.Where(static file => string.IsNullOrWhiteSpace(file.Sha256)))
            {
                File.Delete(Path.Combine(partial, file.FileName));
            }

            var progress = new SynchronousProgress<PullProgress>(value => download.CompletedBytes = value.CompletedBytes ?? download.CompletedBytes);

            // Configs and tokenizer first: a remote-code repo is refused before its weights are fetched.
            var small = manifest.Files.Where(static file => file.Role != BaseCheckpointFileRole.Weights).ToArray();
            _ = await _checkpoints.DownloadAsync(manifest with
            {
                Files = small,
                TotalBytes = small.Sum(static file => file.SizeBytes)
            }, partial, progress, ct);
            await VllmModelArtifacts.RefuseRemoteCodeAsync(partial, small, ct);
            _ = await _checkpoints.DownloadAsync(manifest, partial, progress, ct);

            var files = await VllmModelArtifacts.HashStagedFilesAsync(partial, manifest, ct);
            var expected = files.Select(static file => file.Path).Append(VllmModelLayout.OwnerMarkerFileName).ToHashSet(StringComparer.Ordinal);
            foreach (var extra in Directory.EnumerateFiles(partial).Where(path => !expected.Contains(Path.GetFileName(path))))
            {
                File.Delete(extra);
            }

            // A rename keeps every file's mtime, so the recorded values hold for the published directory.
            _layout.EnsureSafeTree(entry);
            Directory.Move(partial, _layout.ModelDirectory(entry));
            var published = new VllmModelRecord
            {
                Id = entry.Id,
                Repo = entry.Repo,
                Revision = entry.Revision,
                State = VllmModelState.Downloaded,
                ArtifactDigest = VllmModelArtifacts.Digest(files),
                Files = files,
                OwnerToken = owner
            };
            await WriteRecordAsync(entry.Id, published, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await RecordDownloadFailureAsync(entry, "The download was stopped. Download again to resume it.");
        }
        catch (Exception exception) when (exception is VllmModelRefusedException or HuggingFaceDownloadException or BaseCheckpointNotTrainableException)
        {
            await RecordDownloadFailureAsync(entry, exception.Message);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The vLLM model download for {ModelId} failed.", entry.Id);
            await RecordDownloadFailureAsync(entry, "The download failed. Check the network connection and the free disk, then download again to resume it.");
        }
        finally
        {
            _ = _inFlight.TryRemove(entry.Id, out _);
            download.Dispose();
        }
    }

    private async Task RecordDownloadFailureAsync(VllmCatalogEntry entry, string failure)
    {
        try
        {
            if (RecordOf(entry.Id) is { } record)
            {
                await WriteRecordAsync(entry.Id, record with
                {
                    LastFailure = failure
                }, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Detached: nobody observes this. The record stays Downloading, which the card shows as interrupted.
            _logger.LogError(exception, "Recording the failed vLLM download of {ModelId} failed.", entry.Id);
        }
    }

    /// <summary>A running download: its progress, its task, and the model lock it releases when it ends.</summary>
    private sealed class InFlightDownload : IDisposable
    {
        private readonly IDisposable _modelLock;

        public InFlightDownload(long totalBytes, IDisposable modelLock)
        {
            TotalBytes = totalBytes;
            _modelLock = modelLock;
        }

        public long TotalBytes { get; }

        public long CompletedBytes { get; set; }

        public Task Task { get; set; } = Task.CompletedTask;

        public void Dispose() =>
            _modelLock.Dispose();
    }

    private sealed class PreparedDownload
    {
        public BaseCheckpointManifest? Manifest { get; init; }

        /// <summary>The owner token the download marks its staging with.</summary>
        public string Owner { get; init; } = string.Empty;

        public VllmActionResult? Refusal { get; init; }
    }
}
