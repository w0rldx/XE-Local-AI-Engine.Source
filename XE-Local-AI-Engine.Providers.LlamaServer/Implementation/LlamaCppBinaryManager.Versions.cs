namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.ProcessSupervision;

public sealed partial class LlamaCppBinaryManager
{
    private const string StaleSelection = "The llama.cpp selection changed. Refresh the runtime versions and retry.";
    private const string DamagedSelection = "The selected llama.cpp installation is missing or changed. Reinstall that exact build or select another verified version.";

    private volatile LlamaCppBuildReceipt? _verifiedBuild;

    public Task<LlamaBinary> SelectBuildAsync(LlamaCppBuildRequest request, ILlamaServerRuntimeMutationLease mutationLease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mutationLease);
        return InstallTagCoreLockedAsync(request.Tag, request.Asset, request.Sha256, request.DownloadBytes, request.Variant, request.PinVariant, request, ct);
    }

    public async Task<IDisposable?> AcquireUseAsync(LlamaBinary binary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(binary);
        if (_installedRuntimeStore is null || _overrideOptions?.IsActive == true)
        {
            return null;
        }

        var lease = _installedRuntimeStore.AcquireUsage(exclusive: false);
        try
        {
            var installed = await CurrentInventoryAsync(ct).ConfigureAwait(false);
            if (installed is { Removed: true }
                || installed?.SourceBuildPath is not null && ManagedSourceServerPath(installed) != binary.ServerExecutablePath
                || installed is { SourceBuildPath: null } && (installed.Tag != binary.Version || installed.Variant != binary.Variant)
                                                          && (installed.ExactVersion || installed.OperatorSelected || installed.Generation != binary.ResolvedGeneration))
            {
                throw new LlamaRuntimeException(StaleSelection);
            }

            if (installed is { SourceBuildPath: null }
                && !await CanReuseBuildAsync(installed, binary.Version, binary.Variant, ct).ConfigureAwait(false))
            {
                throw new LlamaRuntimeException(DamagedSelection);
            }

            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    private async Task<InstalledRuntimeState?> CurrentInventoryAsync(CancellationToken ct)
    {
        if (_installedRuntimeStore is null)
        {
            return null;
        }

        return await _installedRuntimeStore.ReadInventoryAsync(ct).ConfigureAwait(false);
    }

    private async Task<LlamaBinary> ChangeExactVariantAsync(InstalledRuntimeState installed, GpuVariant variant, bool operatorRequested,
        bool pinVariant, CancellationToken ct)
    {
        if (installed.OperatorSelected && !operatorRequested)
        {
            throw new LlamaRuntimeException(StaleSelection);
        }

        var cached = installed.Builds.FirstOrDefault(b => b.Tag == installed.Tag && b.Variant == variant);
        LlamaCppReleaseAsset? asset = null;
        if (cached is null)
        {
            if (!operatorRequested && _implicitAcquisitionPolicy is not null
                                   && await _implicitAcquisitionPolicy.GetRefusalAsync(ct).ConfigureAwait(false) is { } refusal)
            {
                throw new LlamaRuntimeNotInstalledException(refusal);
            }

            var result = _catalog is null ? null : await _catalog.ResolveAssetAsync(installed.Tag, _os, _arch, variant, ct).ConfigureAwait(false);
            if (result is not { Asset: not null } || result.Tag != installed.Tag)
            {
                throw new LlamaRuntimeException("No verified release asset is available for this variant at the selected llama.cpp tag.");
            }

            asset = result.Asset;
        }

        var request = new LlamaCppBuildRequest
        {
            Tag = installed.Tag,
            Variant = variant,
            PinVariant = pinVariant,
            ExpectedGeneration = installed.Generation,
            AllowDownload = cached is null,
            DownloadBytes = asset?.Size ?? 0,
            Asset = cached?.Asset ?? asset!.Name,
            Sha256 = cached?.Sha256 ?? asset!.Digest
        };
        return await InstallTagCoreLockedAsync(request.Tag, request.Asset, request.Sha256, request.DownloadBytes, variant, pinVariant, request, ct).ConfigureAwait(false);
    }

    private IDisposable? AcquireChange()
    {
        var lease = _installedRuntimeStore?.AcquireUsage(exclusive: true);
        try
        {
            // A killed parent releases flock before the child necessarily exits. Only the startup reaper may kill it.
            var root = Path.Combine(_cacheRoot, "llama.cpp");
            if (lease is not null && new OsStaleProcessScanner("llama-server").EnumerateProcesses()
                                                                              .Any(process => process.ExecutablePath is { } path && PathContainment.IsUnderRoot(path, root)))
            {
                throw new LlamaRuntimeException("A llama-server child is still using the shared runtime. Stop it before changing versions.");
            }

            return lease;
        }
        catch
        {
            lease?.Dispose();
            throw;
        }
    }

    private static void CheckGeneration(InstalledRuntimeState? state, long expected)
    {
        if ((state?.Generation ?? 0) != expected)
        {
            throw new LlamaRuntimeException(StaleSelection);
        }
    }

    private async Task<bool> CanReuseBuildAsync(InstalledRuntimeState? state, string tag, GpuVariant variant, CancellationToken ct)
    {
        if (state?.Builds.FirstOrDefault(b => b.Tag == tag && b.Variant == variant) is not { } receipt)
        {
            // Pre-receipt installations still use the legacy automatic policy.
            return state is not { ExactVersion: true };
        }

        try
        {
            var directory = Path.Combine(_cacheRoot, "llama.cpp", tag, VariantSlug(variant));
            return await VerifiedBuildOrNullAsync(directory, receipt, ct).ConfigureAwait(false) is not null;
        }
        catch (Exception exception) when (exception is LlamaRuntimeException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task<bool> IsBuildUnchangedAsync(LlamaCppBuildReceipt receipt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.TreeStamp is null || !IsValidTag(receipt.Tag) || !Enum.IsDefined(receipt.Variant))
        {
            return false;
        }

        var directory = Path.Combine(_cacheRoot, "llama.cpp", receipt.Tag, VariantSlug(receipt.Variant));
        try
        {
            return Directory.Exists(directory) && await MatchesStampAsync(directory, receipt, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is LlamaRuntimeException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<bool> MatchesStampAsync(string directory, LlamaCppBuildReceipt receipt, CancellationToken ct, bool allowPersisted = true)
    {
        var current = await MeasureAsync(directory, receipt.Tag, receipt.Variant, receipt.Asset, receipt.Sha256, receipt.CompanionSha256, ct,
            metadataOnly: true).ConfigureAwait(false);
        var verified = _verifiedBuild;
        return current.Bytes == receipt.Bytes && ((allowPersisted && current.TreeStamp == receipt.TreeStamp)
                                                  || (verified?.Id == receipt.Id && verified.TreeSha256 == receipt.TreeSha256 && verified.TreeStamp == current.TreeStamp));
    }

    private static async Task<LlamaCppBuildReceipt> MeasureAsync(string directory, string tag, GpuVariant variant, string asset, string archiveDigest,
        string? companionDigest, CancellationToken ct, bool metadataOnly = false)
    {
        LlamaCppSourceBuildService.ValidateTreeLinks(directory, "llama.cpp runtime");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var metadata = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            var path = Path.GetRelativePath(directory, file);
            var target = info.LinkTarget;
            metadata.AppendData(Encoding.UTF8.GetBytes(path + "\0" + target + "\0"));
            if (target is null)
            {
                if (OperatingSystem.IsLinux() && !LinuxFileStatus.TryAppendIdentity(file, directory: false, metadata))
                {
                    throw new LlamaRuntimeException(DamagedSelection);
                }

                if (!OperatingSystem.IsLinux())
                {
                    // Display only. On these platforms timestamp changes cannot replace full verification at launch.
                    metadata.AppendData(BitConverter.GetBytes(info.CreationTimeUtc.Ticks));
                    metadata.AppendData(BitConverter.GetBytes(info.LastWriteTimeUtc.Ticks));
                    metadata.AppendData(BitConverter.GetBytes(info.Length));
                }

                bytes += info.Length;
            }

            if (!metadataOnly)
            {
                var identity = target is null ? await FileSha256.ComputeAsync(file, ct).ConfigureAwait(false) : "link:" + target;
                hash.AppendData(Encoding.UTF8.GetBytes(path + "\0" + identity + "\0"));
            }
        }

        return new LlamaCppBuildReceipt
        {
            Tag = tag,
            Variant = variant,
            Asset = asset,
            Sha256 = archiveDigest,
            CompanionSha256 = companionDigest,
            TreeSha256 = Convert.ToHexStringLower(hash.GetHashAndReset()),
            TreeStamp = Convert.ToHexStringLower(metadata.GetHashAndReset()),
            Bytes = bytes
        };
    }

    private async Task<LlamaCppBuildReceipt?> VerifiedBuildOrNullAsync(string directory, LlamaCppBuildReceipt receipt, CancellationToken ct, bool requireFullHash = false)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        // Only Linux includes the kernel change time. Elsewhere require a full read at least once per process.
        if (!requireFullHash && receipt.TreeStamp is not null
                             && await MatchesStampAsync(directory, receipt, ct, allowPersisted: OperatingSystem.IsLinux()).ConfigureAwait(false))
        {
            return receipt;
        }

        var actual = await MeasureAsync(directory, receipt.Tag, receipt.Variant, receipt.Asset, receipt.Sha256, receipt.CompanionSha256, ct).ConfigureAwait(false);
        if (actual.TreeSha256 != receipt.TreeSha256 || actual.Bytes != receipt.Bytes)
        {
            return null;
        }

        _verifiedBuild = actual;
        return actual;
    }

    private async Task CommitBuildAsync(LlamaCppBuildReceipt build, bool pinVariant, long generation, string? staging, string destination, CancellationToken ct)
    {
        using var recordLock = _installedRuntimeStore is null ? null : await _installedRuntimeStore.AcquireAsync(ct).ConfigureAwait(false);
        var previous = _installedRuntimeStore is null ? null : await _installedRuntimeStore.ReadInventoryAsync(ct).ConfigureAwait(false);
        CheckGeneration(previous, generation);
        if (previous?.SourceBuildPath is not null || _overrideOptions?.IsActive == true)
        {
            throw new LlamaRuntimeException(StaleSelection);
        }

        using var exclusive = AcquireChange();
        ct.ThrowIfCancellationRequested();
        if (staging is not null)
        {
            await StagedDirectoryPublish.PublishAsync(staging, destination, _logger, ct).ConfigureAwait(false);
        }

        if (_installedRuntimeStore is not null)
        {
            var selected = pinVariant || previous is { OperatorSelected: true };
            var state = new InstalledRuntimeState(build.Tag, build.Asset, build.Sha256, build.Variant, _timeProvider.GetUtcNow(), OperatorSelected: selected)
            {
                ExactVersion = true,
                Builds = [build]
            };
            await _installedRuntimeStore.WriteAsync(state, ct).ConfigureAwait(false);
            if (selected)
            {
                _managedCudaSignal?.SetActive(build.Variant);
            }
        }

        _managedCudaSignal?.NotifyBinaryChanged();
    }

    private sealed class PendingBuild
    {
        public required LlamaCppBuildReceipt Build { get; init; }

        public required string Staging { get; init; }

        public required string Destination { get; init; }
    }

    /// <summary>
    ///     Records the runtime <see cref="EnsureBinaryAsync(GpuVariant, CancellationToken)" /> actually resolved on disk into
    ///     <see cref="IInstalledRuntimeStore" />, so a pin-bootstrapped or cached binary surfaces as "Installed" on
    ///     first load without ever having gone through an explicit <see cref="InstallTagAsync(string, string, string, long, GpuVariant, CancellationToken)" />.
    /// </summary>
    /// <remarks>
    ///     <b>Record-integrity invariant:</b> the asset name and SHA256 written here come from <paramref name="pin" />,
    ///     resolved purely by OS, arch and <paramref name="variant" />, so they carry the PINNED-floor asset and digest
    ///     and are truthful ONLY when the resolve landed on that floor — hence the write happens exclusively for the
    ///     pinned tag, the one bootstrap case where the binary is on disk yet no <see cref="InstallTagAsync(string, string, string, long, GpuVariant, CancellationToken)" /> ever ran.
    ///     A non-pinned tag came from an existing install record, the only writer of one, whose values the pin would corrupt.
    /// </remarks>
    private async Task RecordResolvedRuntimeAsync(string resolvedTag, LlamaCppAssetPin pin, GpuVariant variant, bool pinVariant, long generation, PendingBuild? pending, CancellationToken ct)
    {
        if (_installedRuntimeStore is null)
        {
            if (pending is not null)
            {
                await StagedDirectoryPublish.PublishAsync(pending.Staging, pending.Destination, _logger, ct).ConfigureAwait(false);
            }

            return;
        }

        await _sourceMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The gate above only orders THIS process, and installed-runtime.json sits under the shared user-level cache root: the read below and the write at the end
            // of this method are one cross-process critical section too, or a second node adopting a source build between them lands under this prebuilt write.
            using var recordLock = await _installedRuntimeStore.AcquireAsync(ct).ConfigureAwait(false);

            var inventory = await _installedRuntimeStore.ReadInventoryAsync(ct).ConfigureAwait(false);
            var current = inventory is { Removed: true } ? null : inventory;
            if (current?.SourceBuildPath is { Length: > 0 })
            {
                throw new LlamaRuntimeException(ManagedSourceBuildUnavailableMessage);
            }

            if ((inventory?.Generation ?? 0) != generation && pending is null && !pinVariant
                && current?.Tag == resolvedTag && current.Variant == variant)
            {
                // A concurrent install published this same selection while this ensure waited for its directory.
                return;
            }

            CheckGeneration(inventory, generation);
            using var exclusive = pending is not null || pinVariant ? AcquireChange() : null;
            if (pending is not null)
            {
                await StagedDirectoryPublish.PublishAsync(pending.Staging, pending.Destination, _logger, ct).ConfigureAwait(false);
            }

            if (pinVariant)
            {
                await RecordOperatorPinAsync(current, resolvedTag, pin, variant, pending?.Build, ct).ConfigureAwait(false);
                return;
            }

            // Only the pinned floor carries a tag whose asset/digest match the pin we are about to record. A non-pinned
            // resolvedTag came from an existing InstallTagAsync record (already correct) — never overwrite it with pin data.
            if (!string.Equals(resolvedTag, LlamaCppReleasePins.PinnedTag, StringComparison.Ordinal))
            {
                return;
            }

            // Kept: an operator-selected record, and a same-variant record of the same tag (steady state) or a newer one (an explicit install the floor
            // must not downgrade). Replaced: a same-variant record OLDER than the pin (pre pin bump): this ensure just served the pinned tag, and status reads the record.
            if (current is { } existing
                && (existing.OperatorSelected || existing.ExactVersion
                                              || (existing.Variant == variant && !LlamaCppRuntimeTag.IsUpdateAvailable(existing.Tag, resolvedTag))))
            {
                return;
            }

            using var cachedChange = pending is null ? AcquireChange() : null;
            var state = new InstalledRuntimeState(resolvedTag, pin.AssetName, pin.Sha256, variant, _timeProvider.GetUtcNow())
            {
                Builds = pending is null ? [] : [pending.Build]
            };
            await _installedRuntimeStore.WriteAsync(state, ct).ConfigureAwait(false);
        }
        finally
        {
            _sourceMutationGate.Release();
        }
    }

    // Caller holds the record lock. A non-pinned tag whose record names another variant has no truthful asset or digest to record, so only this process's signal
    // carries that pin, until restart.
    private async Task RecordOperatorPinAsync(InstalledRuntimeState? current, string resolvedTag, LlamaCppAssetPin pin, GpuVariant variant, LlamaCppBuildReceipt? receipt, CancellationToken ct)
    {
        if (current is { } existing && existing.Variant == variant && string.Equals(existing.Tag, resolvedTag, StringComparison.Ordinal))
        {
            if (!existing.OperatorSelected || receipt is not null)
            {
                await _installedRuntimeStore!.WriteAsync(existing with
                {
                    Builds = receipt is null ? existing.Builds : [receipt],
                    OperatorSelected = true
                }, ct).ConfigureAwait(false);
            }
        }
        else if (string.Equals(resolvedTag, LlamaCppReleasePins.PinnedTag, StringComparison.Ordinal))
        {
            var state = new InstalledRuntimeState(resolvedTag, pin.AssetName, pin.Sha256, variant, _timeProvider.GetUtcNow(), OperatorSelected: true)
            {
                Builds = receipt is null ? [] : [receipt]
            };
            await _installedRuntimeStore!.WriteAsync(state, ct).ConfigureAwait(false);
        }

        _managedCudaSignal?.SetActive(variant);
    }
}
