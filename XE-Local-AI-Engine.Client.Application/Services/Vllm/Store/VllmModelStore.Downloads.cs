namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Globalization;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using static VllmActionRefusal;

// The staged, hashed download of a catalog or operator-added model: the request-time checks under the model lock, then the detached transfer.
public sealed partial class VllmModelStore
{
    /// <summary>
    ///     Checks the platform, the GPU's compute capability, the pinned manifest and the free disk, records the model
    ///     <c>Downloading</c>, and starts the staged download detached; a downloaded model completes at once.
    /// </summary>
    /// <remarks>An operator-added model downloads its definition's manifest, never a fresh resolve; an invalid one is refused.</remarks>
    /// <exception cref="ArgumentException"><paramref name="modelId" /> is not a known model id.</exception>
    public Task<VllmActionResult> StartDownloadAsync(string modelId, CancellationToken ct)
    {
        var entry = FindEntry(modelId) ?? throw new ArgumentException("Not a vLLM catalog model.", nameof(modelId));
        return StartDownloadCoreAsync(entry, definition: null, overrides: null, ct);
    }

    /// <summary>The download of <paramref name="entry" />; with a <paramref name="definition" />, the first one of an operator-added model (<see cref="AddCustomAsync" />).</summary>
    private async Task<VllmActionResult> StartDownloadCoreAsync(VllmCatalogEntry entry,
        VllmCustomModelDefinition? definition,
        CustomOverrides? overrides,
        CancellationToken ct)
    {
        if (await RecordsRefusalAsync(ct) is { } refused)
        {
            return refused;
        }

        if (definition is null && InvalidReasonOrNull(entry.Id) is { } invalid)
        {
            return Refused(VllmActionOutcome.Failed, invalid);
        }

        var report = await RefreshGpuAsync(ct);
        if (VllmLaunchIdentity.UnsupportedReason(entry, report) is { } unsupported)
        {
            return Refused(VllmActionOutcome.Unsupported, unsupported);
        }

        string? warning = null;
        if (definition is not null && overrides is not null)
        {
            try
            {
                definition = WithOverrides(definition, overrides, report.Gpu!.MemoryTotalMiB, out warning);
            }
            catch (VllmModelRefusedException exception)
            {
                return Refused(VllmActionOutcome.Failed, exception.Message);
            }

            entry = definition.ToEntry();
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

            // A first add has no record to find the pin through, so its lock is taken at the candidate's own repo/revision path.
            modelLock = definition is null
                ? await AcquireModelLockOrNullAsync(entry.Id, TimeSpan.Zero, ct)
                : await _modelLocks.AcquireOrNullAsync(entry.Id, entry, TimeSpan.Zero, ct);
            if (modelLock is null)
            {
                return Refused(VllmActionOutcome.Busy, "A download, verification or delete of this model is already running.");
            }

            if (definition is not null && AddRefusalOrNull(definition) is { } taken)
            {
                return Refused(VllmActionOutcome.Failed, taken);
            }

            var prepared = await PrepareDownloadAsync(entry, definition, ct);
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
            download.Task = Task.Run(() => RunDownloadAsync(entry, manifest, prepared, download), CancellationToken.None);
            return new VllmActionResult
            {
                Outcome = VllmActionOutcome.Started,
                Message = warning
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
    /// <param name="definition">A first add's definition; a recorded custom model downloads its record's.</param>
    private async Task<PreparedDownload> PrepareDownloadAsync(VllmCatalogEntry entry, VllmCustomModelDefinition? definition, CancellationToken ct)
    {
        var record = RecordOf(entry.Id);
        var custom = record?.Custom ?? definition;

        // A custom id downloads only its current definition at the pin its lock was taken on: a Delete or re-add between the request's
        // lookup and the lock must not turn into a fresh resolve that records the id without a definition. Only a catalog id resolves.
        if (VllmCustomModelDefinition.IsCustomId(entry.Id)
            && (custom is null || !string.Equals(custom.Repo, entry.Repo, StringComparison.Ordinal) || !string.Equals(custom.Revision, entry.Revision, StringComparison.Ordinal)))
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed, NoLongerAdded)
            };
        }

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

        // An added model a later catalog adopted keeps its directory until it is deleted; two records naming one would make the file unreadable.
        var directory = VllmModelLayout.RelativeModelDirectory(entry.Repo, entry.Revision);
        if (RecordsSnapshot().Values.Any(other => !string.Equals(other.Id, entry.Id, StringComparison.Ordinal)
                                                  && string.Equals(VllmModelLayout.RelativeModelDirectory(other.Repo ?? string.Empty, other.Revision ?? string.Empty), directory,
                                                      StringComparison.OrdinalIgnoreCase)))
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed, "An added model uses this repo and revision. Delete it, then download this model.")
            };
        }

        _layout.EnsureSafeTree(entry);

        // Only a staging this record wrote is resumed: the download deletes files in it, so an unowned one is never touched.
        // Rechecked here, under the shared path's lock, since another node may have published or staged it meanwhile.
        var partial = _layout.PartialDirectory(entry);
        var owned = record is { State: VllmModelState.Downloading }
                    && string.Equals(record.Repo, entry.Repo, StringComparison.Ordinal)
                    && string.Equals(record.Revision, entry.Revision, StringComparison.Ordinal);

        // Its own published tree: a crash came between the rename and the Downloaded write, so the tree is hashed, not fetched again.
        var published = _layout.ModelDirectory(entry);
        var pending = owned && await VllmModelLayout.IsMarkedByAsync(published, record!, ct);
        if (Directory.Exists(published) && !pending)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed,
                    $"{_layout.RelativeToModels(published)} is not recorded by this node, so the download did not start. {ForeignDirectoryRemedy}")
            };
        }

        if (Directory.Exists(partial) && !(owned && await VllmModelLayout.IsMarkedByAsync(partial, record!, ct)))
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed,
                    $"{_layout.RelativeToModels(partial)} is not recorded by this node, so the download did not start. {ForeignDirectoryRemedy}")
            };
        }

        // An operator-added model is bound to the manifest it was confirmed with: a retry or resume never resolves the repo again.
        var manifest = custom is null
            ? await _checkpoints.ResolveAsync(entry.Repo, entry.Revision, includeServingFiles: true, ct)
            : VllmModelArtifacts.ManifestOf(custom);
        if (VllmModelArtifacts.ManifestRefusal(entry, manifest) is { } invalid)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed, invalid)
            };
        }

        if (pending)
        {
            return await PromotePublishedAsync(entry, record!, manifest, ct);
        }

        // The downloader's own count: a shard interrupted mid-transfer sits in its .part, already on disk. With bytes left the
        // downloader also keeps its margin free, so the check here does too, rather than recording a download that cannot run.
        var remaining = manifest.TotalBytes - await _checkpoints.GetStagedBytesAsync(manifest, partial, ct);
        var required = remaining > 0 ? remaining + _diskMarginBytes : 0;
        var available = _freeSpace.GetAvailableFreeBytes(_layout.Root);
        if (available < required)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.InsufficientDisk,
                    $"The download needs {FormatGigabytes(required)} free; only {FormatGigabytes(available)} is available.")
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
                OwnerToken = owner,
                Custom = custom
            },
            ct);
        return new PreparedDownload
        {
            Manifest = manifest,
            Owner = owner,
            Custom = custom
        };
    }

    /// <summary>
    ///     Records this record's published tree <c>Downloaded</c> once its files are exactly the manifest's, sized and hashed as it or,
    ///     without a published SHA-256, as the download recorded; any difference refuses and changes nothing.
    /// </summary>
    private async Task<PreparedDownload> PromotePublishedAsync(VllmCatalogEntry entry, VllmModelRecord record, BaseCheckpointManifest manifest, CancellationToken ct)
    {
        var directory = _layout.ModelDirectory(entry);
        var present = Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Except([VllmModelLayout.OwnerMarkerFileName], StringComparer.Ordinal)
                               .Order(StringComparer.Ordinal);
        List<VllmModelFileRecord>? files = null;
        if (present.SequenceEqual(manifest.Files.Select(static file => file.FileName).Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            try
            {
                files = await VllmModelArtifacts.HashStagedFilesAsync(directory, manifest, removeMismatch: false, ct);

                // Sized as the manifest says, and a file without a published SHA-256 (a catalog config or template) hashed as the
                // download recorded it before the rename; with no such record it is not trusted, and the tree is not promoted.
                if (!files.Zip(manifest.Files).All(pair => pair.First.SizeBytes == pair.Second.SizeBytes
                                                           && (!string.IsNullOrWhiteSpace(pair.Second.Sha256)
                                                               || record.Files.Any(recorded => string.Equals(recorded.Path, pair.First.Path, StringComparison.Ordinal)
                                                                                               && string.Equals(recorded.Sha256, pair.First.Sha256, StringComparison.Ordinal)))))
                {
                    files = null;
                }
            }
            catch (VllmModelRefusedException)
            {
                // A mismatch: refused below, and the tree stays as it is.
            }
        }

        if (files is null)
        {
            return new PreparedDownload
            {
                Refusal = Refused(VllmActionOutcome.Failed,
                    $"The files at {_layout.RelativeToModels(directory)} carry this node's owner marker but do not match the model's manifest, so nothing was changed. "
                    + "Delete the model, then download it again.")
            };
        }

        await WriteRecordAsync(entry.Id, record with
        {
            State = VllmModelState.Downloaded,
            ArtifactDigest = VllmModelArtifacts.Digest(files),
            Files = files,
            LastFailure = null
        }, ct);
        return new PreparedDownload();
    }

    /// <summary>
    ///     The directories no record owns, less the published tree a <c>Downloading</c> record marked (a crash before its Downloaded
    ///     write): that tree is the record's, and its next download promotes it.
    /// </summary>
    /// <exception cref="IOException">The root, a repo directory or an owner marker cannot be read.</exception>
    private async Task<string[]> ScanUnrecordedAsync(CancellationToken ct)
    {
        var records = RecordsSnapshot();
        var unrecorded = _layout.ScanUnrecorded(AllEntries(), records);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in AllEntries())
        {
            if (records.GetValueOrDefault(entry.Id) is { State: VllmModelState.Downloading } record && VllmModelLayout.RecordedPin(entry, record) is { } pin
                                                                                                    && await VllmModelLayout.IsMarkedByAsync(_layout.ModelDirectory(pin), record, ct))
            {
                _ = pending.Add(_layout.RelativeToModels(_layout.ModelDirectory(pin)));
            }
        }

        return pending.Count == 0 ? unrecorded : [.. unrecorded.Where(directory => !pending.Contains(directory))];
    }

    private async Task RunDownloadAsync(VllmCatalogEntry entry, BaseCheckpointManifest manifest, PreparedDownload prepared, InFlightDownload download)
    {
        var ct = _shutdown.Token;
        var owner = prepared.Owner;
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

            // Refuse changed configs, tokenizers and remote code before fetching weights.
            var smallFiles = manifest.Files.Where(static file => file.Role != BaseCheckpointFileRole.Weights).ToArray();
            var small = manifest with
            {
                Files = smallFiles,
                TotalBytes = smallFiles.Sum(static file => file.SizeBytes)
            };
            _ = await DownloadAndVerifyAsync(small);
            await VllmModelArtifacts.RefuseRemoteCodeAsync(partial, small.Files, ct);
            var files = await DownloadAndVerifyAsync(manifest);
            var expected = files.Select(static file => file.Path).Append(VllmModelLayout.OwnerMarkerFileName).ToHashSet(StringComparer.Ordinal);
            foreach (var extra in Directory.EnumerateFiles(partial).Where(path => !expected.Contains(Path.GetFileName(path))))
            {
                File.Delete(extra);
            }

            // Recorded before the rename: a publish-pending promotion trusts an unhashed small file only against this checked digest.
            var verified = new VllmModelRecord
            {
                Id = entry.Id,
                Repo = entry.Repo,
                Revision = entry.Revision,
                State = VllmModelState.Downloading,
                Files = files,
                OwnerToken = owner,
                Custom = prepared.Custom
            };
            await WriteRecordAsync(entry.Id, verified, ct);

            // A rename keeps every file's mtime, so the recorded values hold for the published directory.
            _layout.EnsureSafeTree(entry);
            Directory.Move(partial, _layout.ModelDirectory(entry));
            await WriteRecordAsync(entry.Id, verified with
            {
                State = VllmModelState.Downloaded,
                ArtifactDigest = VllmModelArtifacts.Digest(files)
            }, CancellationToken.None);

            async Task<List<VllmModelFileRecord>> DownloadAndVerifyAsync(BaseCheckpointManifest batch)
            {
                try
                {
                    _ = await _checkpoints.DownloadAsync(batch, partial, progress, ct);
                }
                catch (HuggingFaceDownloadException exception) when (exception.Reason == HuggingFaceDownloadFailure.HashMismatch)
                {
                    // The shared downloader preserves existing files. Only this owner can discard a confirmed bad staged file.
                    _layout.EnsureSafeTree(entry);
                    if (RecordOf(entry.Id) is { } record && await VllmModelLayout.IsMarkedByAsync(partial, record, ct))
                    {
                        var present = batch.Files.TakeWhile(file => File.Exists(Path.Combine(partial, file.FileName))).ToArray();
                        _ = await VllmModelArtifacts.HashStagedFilesAsync(partial, batch with
                        {
                            Files = present
                        }, removeMismatch: true, ct);
                    }

                    throw;
                }

                return await VllmModelArtifacts.HashStagedFilesAsync(partial, batch, removeMismatch: true, ct);
            }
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

        /// <summary>The operator-added model's definition, which the published record keeps.</summary>
        public VllmCustomModelDefinition? Custom { get; init; }

        public VllmActionResult? Refusal { get; init; }
    }
}
