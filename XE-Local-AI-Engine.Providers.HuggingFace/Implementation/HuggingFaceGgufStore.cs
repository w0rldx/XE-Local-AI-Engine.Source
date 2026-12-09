namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     <see cref="IGgufModelStore" /> over <see cref="HfDownloadClient" /> + <see cref="IHuggingFaceGgufDiscovery" /> +
///     <see cref="GgufModelRegistry" />: ensures a selected GGUF is present (download-if-missing, resume, retry, cancel,
///     offline reuse), resolves model name → file path, lists installed models, and deletes.
/// </summary>
/// <remarks>
///     Concurrent <see cref="EnsureModelAsync" /> calls for the same model name are serialized with a per-name gate.
/// </remarks>
internal sealed class HuggingFaceGgufStore : IGgufModelStore
{
    // The descriptor provider name is the llama.cpp runtime id; the engine lists these descriptors under their routing ids.
    private const string ProviderName = RuntimeIds.LlamaCpp;

    // Capability token surfaced for a model with a local mmproj projector — mirrors the tokens the GGUF
    // capability detector emits (completion/tools/thinking) so a vision model classifies consistently across the system.
    private const string VisionCapability = "vision";
    private readonly IHuggingFaceGgufDiscovery _discovery;

    private readonly HfDownloadClient _downloadClient;

    /// <summary>
    ///     Per-ModelName gate so two concurrent <see cref="EnsureModelAsync" /> calls for the same file do not both
    ///     download.
    /// </summary>
    /// <remarks>
    ///     The set is bounded by the node's model catalog (one entry per distinct model ever ensured for the process
    ///     lifetime), so entries are intentionally never pruned or disposed — the <see cref="SemaphoreSlim" />s hold no
    ///     unmanaged handles and the bound is small.
    /// </remarks>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _ensureGates = new(StringComparer.Ordinal);

    /// <summary>
    ///     Caches the per-file header facts (context length + detected capabilities) read from each installed GGUF
    ///     header, so the model-list endpoint (which hits <see cref="ListInstalledModelsAsync" /> often) never re-reads
    ///     the file.
    /// </summary>
    /// <remarks>
    ///     Keyed by the registry row and the live file's length and last write (<see cref="HeaderFactsCacheKey" />), so a
    ///     re-download or an in-place replacement invalidates the entry. A header read with no metadata is cached too — a model whose header carries none must
    ///     not be re-read on every list; a file that could not be read at all is not, so a transient failure is not kept as "no capabilities".
    /// </remarks>
    private readonly ConcurrentDictionary<HeaderFactsCacheKey, GgufHeaderFacts> _headerFactsCache = new();

    /// <summary>
    ///     Caches the per-file memory-footprint header inputs (param/block/head/embedding/context counts) read from each
    ///     installed GGUF header, so the capacity gate (which can probe per spawn) never re-reads the file.
    /// </summary>
    /// <remarks>
    ///     Keyed identically to the header-facts cache so a re-download (new size/timestamp) naturally invalidates the
    ///     entry; a null-bearing result is cached too, so a header that carries no estimator inputs is read at most once (a file that could not be read is not).
    /// </remarks>
    private readonly ConcurrentDictionary<HeaderFactsCacheKey, GgufHeaderFootprintInputs> _footprintFactsCache = new();

    private readonly GgufHeaderReader _headerReader;
    private readonly ILogger<HuggingFaceGgufStore> _logger;
    private readonly HuggingFaceOptions _options;
    private readonly GgufModelRegistry _registry;
    private readonly TimeProvider _timeProvider;

    public HuggingFaceGgufStore(HfDownloadClient downloadClient,
        IHuggingFaceGgufDiscovery discovery,
        GgufModelRegistry registry,
        GgufHeaderReader headerReader,
        HuggingFaceOptions options,
        ILogger<HuggingFaceGgufStore> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(downloadClient);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(headerReader);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _downloadClient = downloadClient;
        _discovery = discovery;
        _registry = registry;
        _headerReader = headerReader;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async Task<string?> ResolveModelFilePathAsync(string modelName, CancellationToken ct)
    {
        ThrowIfNullOrRoutingId(modelName);

        var entry = await _registry.FindAsync(modelName, ct).ConfigureAwait(false);
        if (entry is null || !File.Exists(entry.LocalPath))
        {
            return null;
        }

        return entry.LocalPath;
    }

    /// <inheritdoc />
    public async Task<string?> ResolveProjectorFilePathAsync(string modelName, CancellationToken ct)
    {
        ThrowIfNullOrRoutingId(modelName);

        var entry = await _registry.FindAsync(modelName, ct).ConfigureAwait(false);
        if (entry?.ProjectorLocalPath is null || !File.Exists(entry.ProjectorLocalPath))
        {
            return null;
        }

        return entry.ProjectorLocalPath;
    }

    /// <inheritdoc />
    public async Task<GgufAdapterLaunch?> ResolveAdapterLaunchAsync(string modelName, CancellationToken ct)
    {
        ThrowIfNullOrRoutingId(modelName);

        var entry = await _registry.FindAsync(modelName, ct).ConfigureAwait(false);
        if (entry?.AdapterFileName is null || !File.Exists(entry.LocalPath))
        {
            return null;
        }

        if (entry.BaseModelName is not { Length: > 0 } baseModelName)
        {
            throw new GgufAdapterBaseModelMissingException("The installed adapter does not record the base model it applies to.");
        }

        var baseEntry = await _registry.FindAsync(baseModelName, ct).ConfigureAwait(false);
        if (baseEntry is null || !File.Exists(baseEntry.LocalPath))
        {
            throw new GgufAdapterBaseModelMissingException("The base model this adapter applies to is not installed. Reinstall the base model or delete the adapter.");
        }

        return new GgufAdapterLaunch
        {
            BaseModelFilePath = baseEntry.LocalPath,
            AdapterFilePath = entry.LocalPath,
            AdapterSizeBytes = entry.AdapterSizeBytes ?? entry.SizeBytes
        };
    }

    /// <inheritdoc />
    public async Task<GgufModelFootprintFacts?> ResolveModelFootprintFactsAsync(string modelName, CancellationToken ct)
    {
        ThrowIfNullOrRoutingId(modelName);

        var entry = await _registry.FindAsync(modelName, ct).ConfigureAwait(false);
        if (entry is null || !File.Exists(entry.LocalPath))
        {
            return null;
        }

        // Quant + file size come from the registry entry (authoritative); the weight/KV inputs come from one tolerant
        // header read. A header failure yields all-null inputs, so the consumer degrades to the file-size weights term.
        var inputs = await ResolveFootprintInputsAsync(entry, ct).ConfigureAwait(false);
        return new GgufModelFootprintFacts
        {
            Quant = entry.Quant,
            FileSizeBytes = entry.SizeBytes,
            ParamCount = inputs.ParamCount,
            BlockCount = inputs.BlockCount,
            AttentionHeadCount = inputs.AttentionHeadCount,
            AttentionHeadCountKV = inputs.AttentionHeadCountKV,
            EmbeddingLength = inputs.EmbeddingLength,
            ContextLength = inputs.ContextLength,
            AttentionKeyLength = inputs.AttentionKeyLength,
            AttentionValueLength = inputs.AttentionValueLength,
            SlidingWindow = inputs.SlidingWindow,
            SlidingWindowPattern = inputs.SlidingWindowPattern,
            ContentIdentity = entry.Sha256 ?? $"{entry.SourceRevision}:{entry.FileName}:{entry.SizeBytes}",
            Architecture = inputs.Architecture,
            ExpertCount = inputs.ExpertCount,
            ExpertUsedCount = inputs.ExpertUsedCount,
            AttentionKeyLengthMla = inputs.AttentionKeyLengthMla,
            AttentionValueLengthMla = inputs.AttentionValueLengthMla,
            FullAttentionInterval = inputs.FullAttentionInterval
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LocalModelDescriptor>> ListInstalledModelsAsync(CancellationToken ct)
    {
        var entries = await _registry.ListAsync(ct).ConfigureAwait(false);

        var descriptors = new List<LocalModelDescriptor>(entries.Count);
        foreach (var entry in entries)
        {
            descriptors.Add(await ToDescriptorAsync(entry, ServedHeaderEntry(entry, entries), ct).ConfigureAwait(false));
        }

        return descriptors;
    }

    // The child loads an adapter's base as its model and serves the base's chat template, so an adapter's header facts are
    // the base's (as ResolveAdapterLaunchAsync finds it); an adapter without its base installed has none, as its launch fails.
    private static GgufModelRegistryEntry? ServedHeaderEntry(GgufModelRegistryEntry entry, IReadOnlyList<GgufModelRegistryEntry> entries) =>
        entry.AdapterFileName is null
            ? entry
            : entries.FirstOrDefault(candidate => string.Equals(candidate.ModelName, entry.BaseModelName, StringComparison.Ordinal));

    /// <inheritdoc />
    public async Task<string> ResolveModelNameAsync(GgufModelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RepoId))
        {
            throw new ArgumentException("Model request must include a repo id.", nameof(request));
        }

        // Same resolution EnsureModelAsync runs, so the returned identity matches what a download will register under.
        var (_, quant, _, _, _) = await ResolveTargetAsync(request, ct).ConfigureAwait(false);
        return GgufModelName.Format(request.RepoId, quant);
    }

    /// <inheritdoc />
    public async Task<GgufModelHandle> EnsureModelAsync(GgufModelRequest request, IProgress<PullProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RepoId))
        {
            throw new ArgumentException("Model request must include a repo id.", nameof(request));
        }

        // Resolve the target file + quant BEFORE keying the gate so the ModelName (repo:quant) is stable.
        var (fileName, quant, fileSizeBytes, fileSha, revision) = await ResolveTargetAsync(request, ct).ConfigureAwait(false);
        var modelName = GgufModelName.Format(request.RepoId, quant);

        var gate = _ensureGates.GetOrAdd(modelName, _ => new SemaphoreSlim(initialCount: 1, maxCount: 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Offline reuse — a verified file already present needs no download.
            var existing = await _registry.FindAsync(modelName, ct).ConfigureAwait(false);
            if (existing is not null && File.Exists(existing.LocalPath))
            {
                EnsureInstalledMatchesPin(existing, request.Revision, revision, fileName, fileSha);

                // Projector backfill is intentionally fail-closed here. Retrofitting a projector changes the complete member set, aggregate fingerprint, universal sidecar, and registry revision and
                // therefore belongs to the coordinated acquisition transaction rather than this legacy offline-reuse fast path.

                progress?.Report(new PullProgress
                {
                    ModelName = modelName,
                    Status = "completed",
                    TotalBytes = existing.SizeBytes,
                    CompletedBytes = existing.SizeBytes
                });
                return ToHandle(existing);
            }

            // Hard containment guard (defense in depth — discovery already filters): never write outside ModelsDirectory.
            var destinationPath = GgufFilePath.ResolveContainedPath(_options.ModelsDirectory, fileName);
            var result = await _downloadClient.DownloadAsync(request.RepoId,
                fileName,
                revision,
                modelName,
                destinationPath,
                fileSizeBytes,
                fileSha,
                progress,
                ct).ConfigureAwait(false);

            // A vision repo ships an mmproj projector the model needs for image input; pull it alongside the weights (auto-pair). A text-only repo has none — FindProjectorAsync returns null. A
            // projector failure never fails the model: it loads text-only. Skipped for a draft file (never a chat model) and for a weights-only GgufModelRequest.IncludeProjector request.
            var projector = GgufDraftModel.IsDraftQuant(quant) || !request.IncludeProjector
                ? ProjectorDownloadResult.None
                : await TryEnsureProjectorAsync(request.RepoId, fileName, revision, ct).ConfigureAwait(false);

            var weightHash = await FileSha256.ComputeAsync(result.LocalPath, ct).ConfigureAwait(false);
            var weightFingerprint = GgufMemberFingerprint.Compute(weightHash, result.SizeBytes);
            var weightRelativePath = GgufFilePath.GetRelativeContainedPath(_options.ModelsDirectory, result.LocalPath);
            var contentMembers = new List<GgufModelContentMember>
            {
                new()
                {
                    RelativePath = weightRelativePath,
                    Role = InstalledModelPhysicalMemberRole.Weight,
                    SizeBytes = result.SizeBytes,
                    Sha256 = weightHash,
                    OwningAliases = [modelName]
                }
            };
            if (projector.LocalPath is not null)
            {
                contentMembers.Add(new GgufModelContentMember
                {
                    RelativePath = projector.RelativePath!,
                    Role = InstalledModelPhysicalMemberRole.Projector,
                    SizeBytes = projector.SizeBytes!.Value,
                    Sha256 = projector.ContentSha256!,
                    OwningAliases = [modelName]
                });
            }

            var modelContentFingerprint = GgufModelContentFingerprint.ComputeV1(contentMembers);
            var acquiredAt = _timeProvider.GetUtcNow();

            var role = request.Role == GgufRole.Unknown ? GgufRole.Chat : request.Role;
            if (GgufDraftModel.IsDraftQuant(quant))
            {
                role = GgufRole.Draft;
            }

            var sourceDisplayName = Path.GetFileName(fileName);
            var entry = new GgufModelRegistryEntry
            {
                ModelName = modelName,
                RepoId = request.RepoId,
                FileName = Path.GetFileName(result.LocalPath),
                Quant = quant,
                LocalPath = result.LocalPath,
                SizeBytes = result.SizeBytes,
                // The download verified the content against the resolve OID or, failing that, the discovery digest we just passed. Persist ONLY that verified hash — never echo an unverified digest,
                // which would be indistinguishable from a real integrity guarantee.
                Sha256 = weightHash,
                SourceRevision = string.IsNullOrEmpty(result.ResolvedRevision) ? revision : result.ResolvedRevision,
                DownloadedAtUtc = acquiredAt,
                // A speculative-decoding drafter is a draft whatever the caller hinted — the picker offers the whole repo through one download action, so a drafter arrives on the same
                // Chat/Unknown-role request as the base weights. The resolved quant carries the marker discovery stamped on it, so it is authoritative.
                Role = role,
                ProjectorFileName = projector.SourceDisplayName,
                ProjectorLocalPath = projector.LocalPath,
                ProjectorSizeBytes = projector.SizeBytes,
                ProjectorSha256 = projector.ContentSha256,
                Origin = LocalModelOrigin.HuggingFace,
                SourceDisplayName = sourceDisplayName,
                MetadataSchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
                ModelContentFingerprint = modelContentFingerprint
            };

            var registryRevision = GgufRegistryRevision.ComputeV1(entry, _options.ModelsDirectory);
            entry = entry with
            {
                RegistryRevision = registryRevision
            };
            var sidecar = new GgufAcquisitionMetadata
            {
                SchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
                RegistryRevision = registryRevision,
                ModelName = modelName,
                Origin = LocalModelOrigin.HuggingFace,
                LocalFileName = entry.FileName,
                Quantization = entry.Quant,
                WeightContentSha256 = weightHash,
                WeightSizeBytes = entry.SizeBytes,
                WeightMemberFingerprint = weightFingerprint,
                SourceDisplayName = sourceDisplayName,
                AcquiredAtUtc = acquiredAt,
                RegistryRepoId = entry.RepoId,
                RegistrySourceRevision = entry.SourceRevision,
                Role = entry.Role,
                ProjectorRelativePath = projector.RelativePath,
                ProjectorSourceDisplayName = projector.SourceDisplayName,
                ProjectorSourceSha256 = projector.SourceSha256,
                ProjectorSourceSizeBytes = projector.SourceSizeBytes,
                ProjectorContentSha256 = projector.ContentSha256,
                ProjectorContentSizeBytes = projector.SizeBytes,
                ProjectorMemberFingerprint = projector.MemberFingerprint,
                ModelContentFingerprint = modelContentFingerprint
            };
            await GgufAcquisitionSidecar.WriteAsync(result.LocalPath + GgufAcquisitionSidecar.Suffix, sidecar, ct).ConfigureAwait(false);

            await _registry.UpsertAsync(entry, ct).ConfigureAwait(false);
            return ToHandle(entry);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public Task DeleteModelAsync(string modelName, CancellationToken ct)
    {
        ThrowIfNullOrRoutingId(modelName);
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException("Installed GGUF deletion must use the coordinated journaled deletion service.");
    }

    // A complete routing id reaching the artifact store is a missed conversion, never "not installed"; keys such as rt:Q4_K_M do not parse as one.
    private static void ThrowIfNullOrRoutingId(string modelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        if (RuntimeModelId.TryParse(modelName, out _, out _))
        {
            throw new ArgumentException($"'{modelName}' is a routing id; the GGUF store takes the model's artifact key.", nameof(modelName));
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string modelName, CancellationToken ct)
    {
        ThrowIfNullOrRoutingId(modelName);

        var entry = await _registry.FindAsync(modelName, ct).ConfigureAwait(false);
        return entry is not null && File.Exists(entry.LocalPath);
    }

    // Resolves the concrete .gguf file for the request: an explicit FileName is used verbatim; otherwise the repo is
    // inspected and the file whose quant matches (request.Quant ?? DefaultQuant) is selected.
    private async Task<ResolvedTarget> ResolveTargetAsync(GgufModelRequest request,
        CancellationToken ct)
    {
        // The header-free listing suffices (no per-file header range reads). It is read AT the requested revision: the download is held to the exact size and digest
        // listed here, and the same file name can differ in both between a pinned commit and the default branch.
        var detail = await _discovery.ListRepoFilesAsync(request.RepoId, request.Revision, ct).ConfigureAwait(false);

        if (request.FileName is not null)
        {
            var byName = detail.Files.FirstOrDefault(file =>
                string.Equals(file.FileName, request.FileName, StringComparison.OrdinalIgnoreCase));
            if (byName is null)
            {
                throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.NotFound,
                    "The requested model file was not found in the repository.");
            }

            EnsureSafeFileName(byName.FileName);
            return new ResolvedTarget(byName.FileName, byName.Quant, byName.SizeBytes, byName.Sha256, PinnedRevision(request.Revision, byName.Revision));
        }

        var targetQuant = request.Quant ?? _options.DefaultQuant;
        var byQuant = detail.Files.FirstOrDefault(file =>
            string.Equals(file.Quant, targetQuant, StringComparison.OrdinalIgnoreCase));

        // A bare base quant (e.g. the default Q4_K_M, or an explicit Q4_K_XL) also resolves to an Unsloth Dynamic file (UD-Q4_K_M) when no exact match exists, so default/base requests still succeed
        // against UD-only repos. An explicit UD- request stays exact — it must not silently fall through to a plain quant.
        if (byQuant is null && !GgufQuantParser.IsDynamic(targetQuant))
        {
            byQuant = detail.Files.FirstOrDefault(file =>
                string.Equals(GgufQuantParser.StripDynamicPrefix(file.Quant), targetQuant, StringComparison.OrdinalIgnoreCase));
        }

        if (byQuant is null)
        {
            throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.NotFound,
                "No GGUF file with the requested quantization was found in the repository.");
        }

        EnsureSafeFileName(byQuant.FileName);
        return new ResolvedTarget(byQuant.FileName, byQuant.Quant, byQuant.SizeBytes, byQuant.Sha256, PinnedRevision(request.Revision, byQuant.Revision));
    }

    /// <summary>
    ///     Refuses to hand back an installed file for a request pinned to a commit the file was not acquired at, keeping the
    ///     installation untouched: the same repo and quant can name different weights at different commits.
    /// </summary>
    /// <remarks>A branch (or no) revision keeps reusing whatever is installed, as offline reuse always has.</remarks>
    private static void EnsureInstalledMatchesPin(GgufModelRegistryEntry installed, string? requestedRevision, string revision, string fileName, string? fileSha)
    {
        if (!HfDownloadClient.IsFullCommitId(requestedRevision)
            || (string.Equals(installed.SourceRevision, revision, StringComparison.OrdinalIgnoreCase)
                && string.Equals(installed.FileName, Path.GetFileName(fileName), StringComparison.Ordinal)
                && (fileSha is null || installed.Sha256 is null || string.Equals(installed.Sha256, fileSha, StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }

        throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.DestinationConflict,
            "This model is already installed from a different revision. Delete it before downloading the requested revision.");
    }

    // The commit the listing resolved wins over the requested ref: a branch keeps moving, so fetching the weights and then the projector through it
    // could pair files from two commits. The requested ref answers only when the listing named no commit.
    private static string PinnedRevision(string? requestedRevision, string listedRevision) =>
        string.IsNullOrEmpty(listedRevision) ? requestedRevision ?? listedRevision : listedRevision;

    private const string ProjectorSubdirectory = "projectors";

    /// <summary>
    ///     Downloads the repo's <c>mmproj</c> projector companion (when it ships one) next to the model and returns its
    ///     filename + local path.
    /// </summary>
    /// <remarks>
    ///     Stored under a NON-scanned <c>projectors/</c> subdirectory keyed by the model's file stem: the projector name embeds the
    ///     model's quant token, so a top-level placement would be mis-registered as a phantom model by the registry rescan, which parses
    ///     a quant from every top-level <c>*.gguf</c>. A projector download must never fail the model — any failure degrades to text-only
    ///     (null path). Cancellation propagates.
    /// </remarks>
    private async Task<ProjectorDownloadResult> TryEnsureProjectorAsync(string repoId,
        string modelFileName,
        string weightsRevision,
        CancellationToken ct)
    {
        try
        {
            // Pin the projector to the SAME commit as the weights: a pinned older model must not pair with a newer, possibly incompatible projector from the repo head. It is looked up AT that
            // commit, so its size and digest are the pinned file's; only when the weights revision is unknown (a rescanned entry) does the default branch answer.
            var lookupRevision = string.IsNullOrWhiteSpace(weightsRevision) ? null : weightsRevision;
            var projector = await _discovery.FindProjectorAsync(repoId, lookupRevision, ct).ConfigureAwait(false);
            if (projector is null || !GgufFilePath.IsSafeRelativePath(projector.FileName))
            {
                return ProjectorDownloadResult.None;
            }

            var localRelativePath = $"{ProjectorSubdirectory}/{Path.GetFileNameWithoutExtension(modelFileName)}.mmproj.gguf";
            var destinationPath = GgufFilePath.ResolveContainedPath(_options.ModelsDirectory, localRelativePath);
            var pinnedRevision = lookupRevision ?? projector.Revision;

            // No progress reporter: the pull UI keys progress by model name and the main weights already reported
            // completion; a second stream under the same name would flip the bar back to "downloading".
            var result = await _downloadClient.DownloadAsync(repoId,
                projector.FileName,
                pinnedRevision,
                $"{repoId} (vision projector)",
                destinationPath,
                projector.SizeBytes,
                projector.Sha256,
                progress: null,
                ct).ConfigureAwait(false);

            _logger.LogInformation("Downloaded the multimodal projector {ProjectorFile} for {RepoId}; image input is available.",
                projector.FileName, repoId);
            var contentSha = await FileSha256.ComputeAsync(result.LocalPath, ct).ConfigureAwait(false);
            return new ProjectorDownloadResult
            {
                SourceDisplayName = projector.FileName,
                RelativePath = localRelativePath,
                LocalPath = result.LocalPath,
                SizeBytes = result.SizeBytes,
                ContentSha256 = contentSha,
                SourceSha256 = NormalizeSha256(projector.Sha256),
                SourceSizeBytes = projector.SizeBytes,
                MemberFingerprint = GgufMemberFingerprint.Compute(contentSha, result.SizeBytes)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download the multimodal projector for {RepoId}; the model will load as text-only.", repoId);
            return ProjectorDownloadResult.None;
        }
    }

    [SuppressMessage("Globalization", "CA1308:Normalize strings to uppercase",
        Justification = "Acquisition metadata requires the canonical lowercase SHA-256 representation validated by the universal sidecar.")]
    private static string? NormalizeSha256(string? sha256) =>
        sha256?.ToLowerInvariant();

    private async Task<LocalModelDescriptor> ToDescriptorAsync(GgufModelRegistryEntry entry, GgufModelRegistryEntry? headerEntry, CancellationToken ct)
    {
        var facts = headerEntry is null ? GgufHeaderFacts.Empty : await ResolveHeaderFactsAsync(headerEntry, ct).ConfigureAwait(false);

        // A model is multimodal (accepts image input) exactly when its mmproj projector companion is present locally — the same file that gates the llama-server --mmproj argument, so the flag never
        // over-claims. Surface the vision capability token too, alongside the chat-template-derived tokens.
        var isMultimodalCapable = entry.ProjectorLocalPath is not null && File.Exists(entry.ProjectorLocalPath);
        var capabilities = isMultimodalCapable
            ? facts.Capabilities.Append(VisionCapability).ToArray()
            : facts.Capabilities;

        return new LocalModelDescriptor
        {
            ModelName = entry.ModelName,
            ProviderName = ProviderName,
            IsAvailable = File.Exists(entry.LocalPath),
            SizeBytes = entry.SizeBytes,
            ModifiedAt = entry.DownloadedAtUtc,
            RevisionFingerprint = entry.Sha256 ?? entry.SourceRevision,
            Origin = entry.Origin,
            ModelContentFingerprint = entry.ModelContentFingerprint,
            MaxContextTokens = facts.MaxContextTokens,
            IsToolCapable = facts.IsToolCapable,
            IsReasoningCapable = facts.IsReasoningCapable,
            IsNativeReasoningCapable = facts.IsNativeReasoningCapable,
            ReasoningBudgetEnforceable = facts.ReasoningBudgetEnforceable,
            IsMultimodalCapable = isMultimodalCapable,
            Capabilities = capabilities,
            // The family is the architecture id; the size is the converter's own label, never derived.
            Family = facts.Family,
            ParameterSize = facts.ParameterSize,
            DecisionType = facts.DecisionType,
            PoolingType = facts.PoolingType,
            HeaderUnread = facts.HeaderUnread,
            HeaderTruncated = facts.HeaderTruncated,
            QuantizationLevel = string.IsNullOrWhiteSpace(entry.Quant) ? null : GgufDraftModel.StripQuantPrefix(entry.Quant)
        };
    }

    // Reads (and caches) the GGUF header facts (context_length + chat-template-derived capabilities) for one installed model in a SINGLE header read. A read failure for one model must never fail the
    // whole list — any error yields the empty facts (unknown context window, no capabilities at all, not even completion), uncached.
    private async Task<GgufHeaderFacts> ResolveHeaderFactsAsync(GgufModelRegistryEntry entry, CancellationToken ct)
    {
        if (!File.Exists(entry.LocalPath))
        {
            return GgufHeaderFacts.Empty;
        }

        var key = HeaderFactsCacheKey.For(entry);
        if (_headerFactsCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        GgufHeaderFacts resolved;
        try
        {
            // Unread now (held open exclusively, say) is not "no template": answered empty but not cached, so the next list reads again.
            if (await _headerReader.FindHeaderFromFileAsync(entry.LocalPath, ct).ConfigureAwait(false) is not { } metadata)
            {
                return GgufHeaderFacts.Unread;
            }

            var capabilities = GgufCapabilityDetector.Detect(metadata.ChatTemplate);
            resolved = new GgufHeaderFacts(ClampContextLength(metadata.ContextLength),
                capabilities.IsToolCapable,
                capabilities.IsReasoningCapable,
                capabilities.IsNativeReasoningCapable,
                capabilities.Capabilities,
                capabilities.ReasoningBudgetEnforceable,
                metadata.Architecture,
                metadata.SizeLabel,
                metadata.DecisionType,
                metadata.PoolingType,
                HeaderTruncated: metadata.IsTruncated);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Defense in depth — the reader is already tolerant, but never let one model's header sink the list.
            _logger.LogDebug(ex, "Failed to read GGUF header for an installed model; reporting unknown context window and no extra capabilities.");
            return GgufHeaderFacts.Unread;
        }

        _headerFactsCache[key] = resolved;
        return resolved;
    }

    /// <summary>
    ///     Reads (and caches) the GGUF header weight/KV inputs for one installed model in a SINGLE header read.
    /// </summary>
    /// <remarks>
    ///     A read failure yields the empty inputs (all-null) so the footprint consumer falls back to the on-disk file
    ///     size for the weights term — a model is never reported "unknown" purely for a header that could not be parsed
    ///     when its size is known. Cancellation propagates; every other failure degrades.
    /// </remarks>
    private async Task<GgufHeaderFootprintInputs> ResolveFootprintInputsAsync(GgufModelRegistryEntry entry, CancellationToken ct)
    {
        var key = HeaderFactsCacheKey.For(entry);
        if (_footprintFactsCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        GgufHeaderFootprintInputs resolved;
        try
        {
            // Unread now is answered empty but not cached, as for the header facts.
            if (await _headerReader.FindHeaderFromFileAsync(entry.LocalPath, ct).ConfigureAwait(false) is not { } metadata)
            {
                return GgufHeaderFootprintInputs.Empty;
            }

            resolved = new GgufHeaderFootprintInputs
            {
                ParamCount = metadata.ParamCount,
                BlockCount = metadata.BlockCount,
                AttentionHeadCount = metadata.AttentionHeadCount,
                AttentionHeadCountKV = metadata.AttentionHeadCountKV,
                EmbeddingLength = metadata.EmbeddingLength,
                ContextLength = metadata.ContextLength,
                AttentionKeyLength = metadata.AttentionKeyLength,
                AttentionValueLength = metadata.AttentionValueLength,
                SlidingWindow = metadata.SlidingWindow,
                SlidingWindowPattern = metadata.SlidingWindowPattern,
                Architecture = metadata.Architecture,
                ExpertCount = metadata.ExpertCount,
                ExpertUsedCount = metadata.ExpertUsedCount,
                AttentionKeyLengthMla = metadata.AttentionKeyLengthMla,
                AttentionValueLengthMla = metadata.AttentionValueLengthMla,
                FullAttentionInterval = metadata.FullAttentionInterval
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Failed to read GGUF header for an installed model's footprint inputs; degrading to file-size weights.");
            return GgufHeaderFootprintInputs.Empty;
        }

        _footprintFactsCache[key] = resolved;
        return resolved;
    }

    // GGUF context_length is a non-negative long; the descriptor exposes int?. Drop non-positive or out-of-range values.
    private static int? ClampContextLength(long? contextLength)
    {
        return contextLength is > 0 and <= int.MaxValue ? (int)contextLength.Value : null;
    }

    private static GgufModelHandle ToHandle(GgufModelRegistryEntry entry)
    {
        return new GgufModelHandle
        {
            ModelName = entry.ModelName,
            LocalPath = entry.LocalPath,
            Quant = entry.Quant,
            SizeBytes = entry.SizeBytes,
            Sha256 = entry.Sha256,
            SourceRevision = entry.SourceRevision,
            Role = entry.Role
        };
    }

    // Untrusted repo input: reject any file name that could escape the models directory before we ever open a handle.
    private static void EnsureSafeFileName(string fileName)
    {
        if (!GgufFilePath.IsSafeRelativePath(fileName))
        {
            throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.NotFound,
                "The repository returned an unsafe model file path.");
        }

        HuggingFaceGgufDiscovery.EnsureSingleFile(fileName);
    }

    // Identity for a downloaded GGUF file: a re-download changes the size and/or download timestamp, so a stale header
    // result (e.g. for a replaced quant at the same path) can never be served from the cache.
    /// <summary>The registry row and the live file's length and last write: a file replaced in place under an unchanged row is read afresh.</summary>
    private readonly record struct HeaderFactsCacheKey(string LocalPath, long SizeBytes, DateTimeOffset DownloadedAtUtc, long FileLength, long FileLastWriteTicks)
    {
        public static HeaderFactsCacheKey For(GgufModelRegistryEntry entry)
        {
            var file = new FileInfo(entry.LocalPath);
            return file.Exists
                ? new HeaderFactsCacheKey(entry.LocalPath, entry.SizeBytes, entry.DownloadedAtUtc, file.Length, file.LastWriteTimeUtc.Ticks)
                : new HeaderFactsCacheKey(entry.LocalPath, entry.SizeBytes, entry.DownloadedAtUtc, FileLength: -1, FileLastWriteTicks: 0);
        }
    }

    private sealed record ProjectorDownloadResult
    {
        public required string? SourceDisplayName { get; init; }

        public required string? RelativePath { get; init; }

        public required string? LocalPath { get; init; }

        public required long? SizeBytes { get; init; }

        public required string? ContentSha256 { get; init; }

        public required string? SourceSha256 { get; init; }

        public required long? SourceSizeBytes { get; init; }

        public required string? MemberFingerprint { get; init; }

        public static ProjectorDownloadResult None { get; } = new()
        {
            SourceDisplayName = null,
            RelativePath = null,
            LocalPath = null,
            SizeBytes = null,
            ContentSha256 = null,
            SourceSha256 = null,
            SourceSizeBytes = null,
            MemberFingerprint = null
        };
    }

    // The per-file header facts surfaced onto the descriptor, derived from one tolerant header read.
    private readonly record struct GgufHeaderFacts(
        int? MaxContextTokens,
        bool IsToolCapable,
        bool IsReasoningCapable,
        bool IsNativeReasoningCapable,
        IReadOnlyList<string> Capabilities,
        bool ReasoningBudgetEnforceable = true,
        string? Family = null,
        string? ParameterSize = null,
        string? DecisionType = null,
        long? PoolingType = null,
        bool HeaderUnread = false,
        bool HeaderTruncated = false)
    {
        // An unreadable header keeps the reasoning-budget flag at its inert TRUE default: the model is also reported
        // non-reasoning here, so nothing reads it, and a false would be a silent instruction to drop the cap.
        public static GgufHeaderFacts Empty { get; } = new(MaxContextTokens: null,
            IsToolCapable: false,
            IsReasoningCapable: false,
            IsNativeReasoningCapable: false,
            [],
            ReasoningBudgetEnforceable: true);

        // The header could not be read now (I/O or access): the same empty facts, flagged so pooling reads as unknown, not absent.
        public static GgufHeaderFacts Unread { get; } = Empty with
        {
            HeaderUnread = true
        };
    }

    // The per-file GGUF header inputs the memory-fit estimator consumes (weights param count + KV-cache dimensions),
    // derived from one tolerant header read. All-null when the header could not be parsed → file-size weights fallback.
    private sealed record GgufHeaderFootprintInputs
    {
        public required long? ParamCount { get; init; }

        public required long? BlockCount { get; init; }

        public required long? AttentionHeadCount { get; init; }

        public required long? AttentionHeadCountKV { get; init; }

        public required long? EmbeddingLength { get; init; }

        public required long? ContextLength { get; init; }

        public long? AttentionKeyLength { get; init; }

        public long? AttentionValueLength { get; init; }

        public long? SlidingWindow { get; init; }

        public long? SlidingWindowPattern { get; init; }

        public string? Architecture { get; init; }

        public long? ExpertCount { get; init; }

        public long? ExpertUsedCount { get; init; }

        public long? AttentionKeyLengthMla { get; init; }

        public long? AttentionValueLengthMla { get; init; }

        public long? FullAttentionInterval { get; init; }

        public static GgufHeaderFootprintInputs Empty { get; } = new()
        {
            ParamCount = null,
            BlockCount = null,
            AttentionHeadCount = null,
            AttentionHeadCountKV = null,
            EmbeddingLength = null,
            ContextLength = null,
            AttentionKeyLength = null,
            AttentionValueLength = null,
            SlidingWindow = null,
            SlidingWindowPattern = null,
            Architecture = null,
            ExpertCount = null,
            ExpertUsedCount = null,
            AttentionKeyLengthMla = null,
            AttentionValueLengthMla = null,
            FullAttentionInterval = null
        };
    }

    /// <summary>The concrete repo file a model request resolves to, with the revision the download will pin.</summary>
    private sealed record ResolvedTarget(string FileName, string Quant, long SizeBytes, string? Sha256, string Revision);
}
