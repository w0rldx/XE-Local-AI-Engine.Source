namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     <see cref="IImageModelStore" /> over the reused <see cref="HfDownloadClient" /> + <see cref="ImageModelRegistry" />:
///     ensures every part of a diffusion-model file-set is present, resolves a model name to its part paths, lists
///     installed models, and deletes.
/// </summary>
/// <remarks>
///     Download-if-missing, resume, retry, cancel and offline reuse. Mirrors <see cref="HuggingFaceGgufStore" /> but
///     every operation is over a file-<b>set</b>. Downloads and deletion serialize per model.
/// </remarks>
internal sealed class HuggingFaceImageModelStore : IImageModelStore
{
    // The image runtime provider name — the agreed constant for the host-process sd-server runtime. Kept as a local
    // constant so this store never takes a compile dependency on the StableDiffusionCpp provider (layer isolation).
    private const string ProviderName = "stable-diffusion.cpp";

    // The default HF revision to pull a part at when the request does not pin one. HfDownloadClient resolves the actual
    // commit and returns it; the registry records the resolved revision.
    private const string DefaultRevision = "main";

    private readonly HfDownloadClient _downloadClient;

    // Delete accepts arbitrary names. Bound the number of gates while still allowing concurrent downloads.
    private readonly SemaphoreSlim[] _modelGates = Enumerable.Range(0, 32).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ILogger<HuggingFaceImageModelStore> _logger;
    private readonly ImageModelStoreOptions _options;
    private readonly ImageModelRegistry _registry;
    private readonly TimeProvider _timeProvider;

    public HuggingFaceImageModelStore(HfDownloadClient downloadClient,
        ImageModelRegistry registry,
        ImageModelStoreOptions options,
        ILogger<HuggingFaceImageModelStore> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(downloadClient);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _downloadClient = downloadClient;
        _registry = registry;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImageModelPart>?> ResolveModelPartsAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        return (await _registry.FindAsync(modelName, ct).ConfigureAwait(false))?.Parts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LocalModelDescriptor>> ListInstalledModelsAsync(CancellationToken ct)
    {
        var entries = await _registry.ListAsync(ct).ConfigureAwait(false);
        return entries.Select(ToDescriptor).ToList();
    }

    /// <inheritdoc />
    public async Task<ImageModelHandle> EnsureModelAsync(ImageModelRequest request, IProgress<PullProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ModelName) || string.IsNullOrWhiteSpace(request.RepoId))
        {
            throw new ArgumentException("Image model request must include a model name and a repo id.", nameof(request));
        }

        if (request.Parts.Count == 0)
        {
            throw new ArgumentException("Image model request must include at least one weight part.", nameof(request));
        }

        if (ImageWeightLayout.HasConflictingFiles(request.Parts.Select(static part => part.FileName)))
        {
            throw new ArgumentException(ImageWeightLayout.ConflictingFilesMessage, nameof(request));
        }

        var gate = GateFor(request.ModelName);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await _registry.FindForWriteAsync(request.ModelName, ct).ConfigureAwait(false);
            if (existing is not null && (existing.Family != request.Family || existing.Kind != request.Kind
                                                                           || !string.Equals(existing.RepoId, request.RepoId, StringComparison.Ordinal)))
            {
                throw new ImageModelInUseException("This name already identifies a different installed image model.");
            }

            if (existing is not null && MatchesRequest(existing, request))
            {
                foreach (var part in existing.Parts)
                {
                    _ = await HfDownloadClient.VerifyHashAsync(part.LocalPath, part.Sha256, discardPartial: false, ct).ConfigureAwait(false);
                }

                progress?.Report(new PullProgress
                {
                    ModelName = request.ModelName,
                    Status = "completed",
                    TotalBytes = existing.SizeBytes,
                    CompletedBytes = existing.SizeBytes
                });
                return ToHandle(existing);
            }

            // A catalog can add a role. Changing or dropping a registered file requires explicit removal first.
            if (existing is not null && existing.Parts.Any(part => !request.Parts.Any(requested => MatchesPart(part, requested))))
            {
                throw new ImageModelInUseException("The requested files conflict with the installed image model. Choose another model name.");
            }

            var revision = string.IsNullOrWhiteSpace(request.Revision) ? DefaultRevision : request.Revision;
            var modelDirectory = SafeModelDirectorySegment(request.ModelName);

            var parts = new List<ImageModelPart>(request.Parts.Count);
            var resolvedRevision = revision;
            long totalBytes = 0;

            var partCount = request.Parts.Count;
            // A set total is only honest when EVERY part declares a size: summing the known ones would report a total the transfer will overshoot, and a progress bar that passes 100% is worse than
            // one that admits it cannot compute a percentage.
            long? knownSetTotal = request.Parts.All(part => part.SizeBytes is > 0)
                ? request.Parts.Sum(part => part.SizeBytes!.Value)
                : null;
            var partIndex = 0;

            try
            {
                foreach (var partRequest in request.Parts)
                {
                    ct.ThrowIfCancellationRequested();
                    partIndex++;
                    EnsureSafeFileName(partRequest.FileName);

                    var registered = existing?.Parts.FirstOrDefault(part => MatchesPart(part, partRequest));
                    var relativePath = registered is null
                        ? $"{modelDirectory}/{partRequest.FileName}"
                        : Path.GetRelativePath(_options.ModelsDirectory, registered.LocalPath);
                    var destinationPath = GgufFilePath.ResolveContainedPath(_options.ModelsDirectory, relativePath);
                    var expectedSize = registered?.SizeBytes ?? partRequest.SizeBytes;
                    var expectedHash = string.IsNullOrWhiteSpace(partRequest.Sha256) ? registered?.Sha256 : partRequest.Sha256;

                    if (HfDownloadClient.HasLinkedFile(_options.ModelsDirectory, destinationPath))
                    {
                        throw new ImageModelInUseException("The image model contains a linked file or directory. Check the models directory.");
                    }

                    // A previous attempt can leave complete parts before it publishes the file-set.
                    if (expectedSize is { } size && HfDeclaredSize.MatchesFile(destinationPath, size))
                    {
                        var digest = await HfDownloadClient.VerifyHashAsync(destinationPath, expectedHash, discardPartial: false, ct).ConfigureAwait(false);
                        totalBytes += size;
                        parts.Add(new ImageModelPart
                        {
                            Role = partRequest.Role,
                            FileName = partRequest.FileName,
                            LocalPath = destinationPath,
                            SizeBytes = size,
                            Sha256 = digest
                        });
                        continue;
                    }

                    // Only an unregistered leftover can be discarded. A failed transfer must leave installed files intact.
                    if (registered is not null ? File.Exists(destinationPath) : !TryDeleteFile(destinationPath))
                    {
                        throw new ImageModelInUseException("The existing image model file could not be safely replaced. Check the installed model.");
                    }

                    // Report set-relative bytes so a multi-part download shows one advancing bar instead of a bar that
                    // fills and snaps back to zero once per part.
                    var partProgress = progress is null
                        ? null
                        // totalBytes is the running sum of every part already finished, i.e. exactly the set-relative
                        // offset this part's byte counts must be added to.
                        : new SetProgressAdapter(progress, request.ModelName, totalBytes, knownSetTotal, partIndex, partCount);

                    // A part may name its own repo (a file-set split across repos — see ImageModelPartRequest.RepoId). The set-level revision pins the SET's repo, so a part sourced elsewhere resolves
                    // that repo's default branch rather than being handed a commit SHA that does not exist there.
                    var partRepoId = string.IsNullOrWhiteSpace(partRequest.RepoId) ? request.RepoId : partRequest.RepoId;
                    var isSetRepo = string.Equals(partRepoId, request.RepoId, StringComparison.Ordinal);
                    var partRevision = isSetRepo ? revision : DefaultRevision;

                    var result = await _downloadClient.DownloadAsync(partRepoId,
                        partRequest.FileName,
                        partRevision,
                        request.ModelName,
                        destinationPath,
                        // A real size makes the pre-flight disk check actually run (it early-returns on 0). Checking per part is enough for the whole set: each check reads CURRENT free space, and
                        // earlier parts have already been written by the time a later one is checked.
                        expectedSize ?? 0,
                        expectedHash,
                        partProgress,
                        ct).ConfigureAwait(false);

                    // The entry records ONE source revision, which belongs to the set's repo — an override part's
                    // revision would otherwise overwrite it with a commit from a completely different repository.
                    if (isSetRepo && !string.IsNullOrEmpty(result.ResolvedRevision))
                    {
                        resolvedRevision = result.ResolvedRevision;
                    }

                    totalBytes += result.SizeBytes;
                    parts.Add(new ImageModelPart
                    {
                        Role = partRequest.Role,
                        FileName = partRequest.FileName,
                        LocalPath = result.LocalPath,
                        SizeBytes = result.SizeBytes,
                        // Only the verified hash — the discovery digest we passed was used for verification, never echoed.
                        Sha256 = result.Sha256
                    });
                }
            }
            catch
            {
                // A download that never wrote a byte (a mistyped weight file 404s) still left the model's directory behind, so a failed attempt accumulated an orphan empty folder under
                // models/images/. Remove it — but ONLY when empty, so a partially-transferred .part file survives for the next attempt to resume from.
                TryDeleteEmptyDirectory(modelDirectory);
                throw;
            }

            var entry = new ImageModelRegistryEntry
            {
                ModelName = request.ModelName,
                RepoId = request.RepoId,
                Family = request.Family,
                Kind = request.Kind,
                Parts = parts,
                SizeBytes = totalBytes,
                SourceRevision = resolvedRevision,
                DownloadedAtUtc = _timeProvider.GetUtcNow()
            };

            await _registry.UpsertAsync(entry, ct).ConfigureAwait(false);
            return ToHandle(entry);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteModelAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var gate = GateFor(modelName);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = await _registry.FindForWriteAsync(modelName, ct).ConfigureAwait(false);
            if (entry is null)
            {
                return;
            }

            var undeleted = 0;
            foreach (var path in entry.Parts.Select(static part => part.LocalPath))
            {
                if (!TryDeleteFile(path))
                {
                    undeleted++;
                }

                // Partial files are resumable scratch. Leftovers must not hide a successful weight deletion.
                HfDownloadClient.DiscardPartial(path + HfDownloadClient.PartSuffix);
            }

            if (undeleted > 0)
            {
                _logger.LogWarning("Could not delete {UndeletedCount} weight file(s) for image model {ModelName}. Keeping the registry entry.",
                    undeleted,
                    modelName);
                throw new ImageModelInUseException("The model weights are still in use and could not be deleted. Eject the image runtime and try again.");
            }

            await _registry.RemoveAsync(modelName, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        return await _registry.FindAsync(modelName, ct).ConfigureAwait(false) is not null;
    }

    private SemaphoreSlim GateFor(string modelName) =>
        _modelGates[(StringComparer.OrdinalIgnoreCase.GetHashCode(SafeModelDirectorySegment(modelName)) & int.MaxValue) % _modelGates.Length];

    // A catalog can grow new roles. Keep the offline fast path only for the same verified file-set.
    private static bool MatchesRequest(ImageModelRegistryEntry entry, ImageModelRequest request) =>
        entry.Parts.All(part => HfDeclaredSize.MatchesFile(part.LocalPath, part.SizeBytes))
        && request.Parts.All(requested => entry.Parts.Any(part => MatchesPart(part, requested)
                                                                  && (string.IsNullOrWhiteSpace(requested.Sha256) ||
                                                                      string.Equals(part.Sha256, requested.Sha256, StringComparison.OrdinalIgnoreCase))));

    private static bool MatchesPart(ImageModelPart part, ImageModelPartRequest requested) =>
        part.Role == requested.Role
        && string.Equals(part.FileName, requested.FileName, StringComparison.Ordinal)
        && (requested.SizeBytes is not > 0 || part.SizeBytes == requested.SizeBytes);

    private static LocalModelDescriptor ToDescriptor(ImageModelRegistryEntry entry)
    {
        return new LocalModelDescriptor
        {
            ModelName = entry.ModelName,
            ProviderName = ProviderName,
            IsAvailable = true,
            SizeBytes = entry.SizeBytes,
            ModifiedAt = entry.DownloadedAtUtc,
            // Image models carry no text-generation context window / chat-template capabilities.
            MaxContextTokens = null
        };
    }

    private static ImageModelHandle ToHandle(ImageModelRegistryEntry entry)
    {
        return new ImageModelHandle
        {
            ModelName = entry.ModelName,
            Family = entry.Family,
            Kind = entry.Kind,
            Parts = entry.Parts
        };
    }

    // Untrusted repo input: reject any file name that could escape the models directory before we ever open a handle.
    private static void EnsureSafeFileName(string fileName)
    {
        if (!GgufFilePath.IsSafeRelativePath(fileName))
        {
            throw new ArgumentException("The image model part file name is not a safe relative path.", nameof(fileName));
        }
    }

    /// <summary>
    ///     Derives a file-safe, single-segment subdirectory name from the (possibly repo-qualified) model name, so each
    ///     model's parts are isolated and two models can never collide on a shared part file name.
    /// </summary>
    /// <remarks>
    ///     The readable half of the name is a LOSSY sanitization — every unsafe character collapses to <c>_</c>, so <c>owner/model</c>
    ///     and <c>owner_model</c> both reduce to <c>owner_model</c>. Two distinct models sharing a directory is not cosmetic: if their
    ///     file-sets contain the same leaf name (they usually do — <c>model.safetensors</c>, <c>vae.safetensors</c>), the second install
    ///     silently overwrites the first's weights, and deleting either removes the file the other still points at. The suffix is a hash
    ///     of the ORIGINAL name, which restores the uniqueness the sanitizer throws away.
    /// </remarks>
    internal static string SafeModelDirectorySegment(string modelName)
    {
        var readable = LegacyDirectorySegment(modelName);
        while (readable.Contains("..", StringComparison.Ordinal))
        {
            readable = readable.Replace("..", ".", StringComparison.Ordinal);
        }

        // Truncated to keep the path short; collision resistance here only has to separate the handful of models one node installs, not resist an adversary — and the name is operator-supplied, not
        // attacker-supplied. Left as the uppercase hex Convert.ToHexString returns: lowercasing it is purely cosmetic and CA1308 rejects ToLowerInvariant for normalization.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(modelName)).AsSpan(start: 0, length: 4));
        return $"{readable}-{hash}";
    }

    // Older versions used the sanitized name alone. Only registry entries can refer to this layout.
    internal static string LegacyDirectorySegment(string modelName)
    {
        var builder = new StringBuilder(modelName.Length);
        foreach (var ch in modelName)
        {
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        var segment = builder.ToString().Trim('.');
        return segment.Length == 0 ? "model" : segment;
    }

    // Only remove an empty directory, preserving any resumable file after a failed download.
    private void TryDeleteEmptyDirectory(string modelDirectorySegment)
    {
        try
        {
            var directory = GgufFilePath.ResolveContainedPath(_options.ModelsDirectory, modelDirectorySegment);
            if (!PathContainment.IsLink(directory) && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogDebug(exception, "Could not remove the empty image-model directory after a failed download.");
        }
    }

    /// <summary>
    ///     Deletes <paramref name="path" /> if present, reporting whether the file is gone afterwards. An absent file
    ///     counts as deleted (the caller's goal is its absence, not the act); a locked or unreadable one does not.
    /// </summary>
    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
