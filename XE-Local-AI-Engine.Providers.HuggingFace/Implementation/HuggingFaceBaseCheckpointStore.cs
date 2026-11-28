namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>
///     <see cref="IBaseCheckpointStore" /> over the reused <see cref="HfHubClient" /> + <see cref="HfDownloadClient" />.
/// </summary>
/// <remarks>
///     Mirrors <see cref="HuggingFaceImageModelStore" />: the download primitive is single-file, and everything here is
///     the multi-file orchestration on top of it — per-file staging, reuse of already-complete files, and one
///     set-relative progress bar instead of one bar per shard.
/// </remarks>
internal sealed class HuggingFaceBaseCheckpointStore : IBaseCheckpointStore
{
    // Exact file names that are always required when present. Anything ending in .safetensors is picked up separately.
    private static readonly string[] ConfigFileNames =
    [
        "config.json",
        "generation_config.json",
        "model.safetensors.index.json"
    ];

    private static readonly string[] TokenizerFileNames =
    [
        "tokenizer.json",
        "tokenizer_config.json",
        "special_tokens_map.json",
        "tokenizer.model",
        "vocab.json",
        "merges.txt",
        "added_tokens.json",
        "chat_template.jinja"
    ];

    // Root files only a serving runtime reads (vision processors, the quantization recipe); training never needs them.
    private static readonly string[] ServingFileNames =
    [
        "preprocessor_config.json",
        "processor_config.json",
        "chat_template.json",
        "hf_quant_config.json",
        "video_preprocessor_config.json"
    ];

    private static readonly string[] PickleWeightExtensions = [".bin", ".pt", ".pth", ".pkl", ".ckpt"];

    private readonly HfDownloadClient _downloadClient;
    private readonly HfHubClient _hubClient;
    private readonly ILogger<HuggingFaceBaseCheckpointStore> _logger;

    public HuggingFaceBaseCheckpointStore(HfHubClient hubClient,
        HfDownloadClient downloadClient,
        ILogger<HuggingFaceBaseCheckpointStore> logger)
    {
        ArgumentNullException.ThrowIfNull(hubClient);
        ArgumentNullException.ThrowIfNull(downloadClient);
        ArgumentNullException.ThrowIfNull(logger);
        _hubClient = hubClient;
        _downloadClient = downloadClient;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<BaseCheckpointManifest> ResolveAsync(string repoId, string? revision, CancellationToken ct) =>
        ResolveAsync(repoId, revision, includeServingFiles: false, ct);

    /// <inheritdoc />
    public async Task<BaseCheckpointManifest> ResolveAsync(string repoId, string? revision, bool includeServingFiles, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);

        // Read the metadata AT the requested revision. Labeling the default branch's file list with a pinned revision describes a checkpoint that may not exist: the download then fetches those names
        // at the pin, and a file the pin does not have (or has at another size) fails mid-transfer rather than at resolve time.
        var detail = await _hubClient.GetRepoAsync(repoId, revision, ct).ConfigureAwait(false)
                     ?? throw new BaseCheckpointNotTrainableException("The base checkpoint repository could not be read from Hugging Face.");

        // The commit is the checkpoint's identity: a branch name moves, so storing "main" would let the same row describe different weights over time.
        if (string.IsNullOrWhiteSpace(detail.Revision))
        {
            throw new BaseCheckpointNotTrainableException("Hugging Face did not report a commit for this checkpoint, so it cannot be pinned.");
        }

        var files = new List<BaseCheckpointFile>();
        foreach (var file in detail.Files)
        {
            // Untrusted repo input: a sibling whose name could escape the artifact directory is dropped rather than
            // downloaded, before it ever reaches a path composition.
            if (!GgufFilePath.IsSafeRelativePath(file.FileName))
            {
                _logger.LogWarning("Skipping a base-checkpoint file with an unsafe name in repository {RepoId}.", repoId);
                continue;
            }

            if (includeServingFiles && IsRootPickleWeight(file.FileName))
            {
                throw new BaseCheckpointNotTrainableException(
                    $"The repository ships the pickle weight file {file.FileName}, which a serving runtime is never handed.");
            }

            var role = ClassifyFile(file.FileName)
                       ?? (includeServingFiles && Array.Exists(ServingFileNames, name => string.Equals(name, file.FileName, StringComparison.OrdinalIgnoreCase))
                           ? BaseCheckpointFileRole.Config
                           : null);
            if (role is null)
            {
                continue;
            }

            files.Add(new BaseCheckpointFile
            {
                Role = role.Value,
                FileName = file.FileName,
                SizeBytes = file.SizeBytes,
                Sha256 = file.Sha256
            });
        }

        if (!files.Exists(static file => file.Role == BaseCheckpointFileRole.Weights))
        {
            // A GGUF-only repo is the common case here: it has a config and a tokenizer but nothing trainable.
            throw new BaseCheckpointNotTrainableException(
                "The selected repository has no safetensors weights, so it cannot be fine-tuned. Choose the original base checkpoint repository rather than a quantized copy.");
        }

        return new BaseCheckpointManifest
        {
            RepoId = detail.RepoId,
            Revision = detail.Revision,
            Files = files,
            TotalBytes = files.Sum(static file => file.SizeBytes),
            License = detail.License,
            IsGated = detail.IsGated
        };
    }

    /// <inheritdoc />
    public async Task<BaseCheckpointManifest> DownloadAsync(BaseCheckpointManifest manifest,
        string destinationDirectory,
        IProgress<PullProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        Directory.CreateDirectory(destinationDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destinationDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // A set total is only honest when every file declares a size; summing the known ones would report a total the
        // transfer overshoots, and a bar that passes 100% is worse than one that admits it cannot compute a percentage.
        long? knownSetTotal = manifest.Files.All(static file => file.SizeBytes > 0)
            ? manifest.Files.Sum(static file => file.SizeBytes)
            : null;

        var downloaded = new List<BaseCheckpointFile>(manifest.Files.Count);
        long completedBytes = 0;
        var index = 0;

        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            index++;

            var destinationPath = GgufFilePath.ResolveContainedPath(destinationDirectory, file.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

            // Reuse a file this artifact already has. Without it, a set that failed on its last shard re-downloads every
            // earlier shard on the next attempt — tens of gigabytes of pointless transfer for a large checkpoint.
            if (TryReuseCompletedFile(destinationPath, file, out var reusedSize))
            {
                completedBytes += reusedSize;
                downloaded.Add(file with
                {
                    LocalPath = destinationPath,
                    SizeBytes = reusedSize
                });
                continue;
            }

            var fileProgress = progress is null
                ? null
                : new SetProgressAdapter(progress, manifest.RepoId, completedBytes, knownSetTotal, index, manifest.Files.Count);

            var result = await _downloadClient.DownloadAsync(manifest.RepoId,
                file.FileName,
                manifest.Revision,
                manifest.RepoId,
                destinationPath,
                file.SizeBytes,
                file.Sha256,
                fileProgress,
                ct).ConfigureAwait(false);

            completedBytes += result.SizeBytes;
            downloaded.Add(file with
            {
                LocalPath = result.LocalPath,
                SizeBytes = result.SizeBytes,
                // Only the verified hash — the discovery digest we passed was used for verification, never echoed.
                Sha256 = result.Sha256
            });
        }

        return manifest with
        {
            Files = downloaded,
            TotalBytes = completedBytes
        };
    }

    /// <inheritdoc />
    public async Task<long> GetStagedBytesAsync(BaseCheckpointManifest manifest, string destinationDirectory, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        long staged = 0;
        foreach (var file in manifest.Files)
        {
            var destinationPath = GgufFilePath.ResolveContainedPath(destinationDirectory, file.FileName);
            var partBytes = await HfDownloadClient.GetCompletedPartBytesAsync(destinationPath + HfDownloadClient.PartSuffix, ct).ConfigureAwait(false);
            staged += TryReuseCompletedFile(destinationPath, file, out var reusedSize) ? reusedSize : Math.Min(file.SizeBytes, partBytes);
        }

        return staged;
    }

    /// <inheritdoc />
    public async Task<BaseCheckpointManifest> FetchConfigAsync(string repoId, string? revision, string destinationDirectory, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);

        var detail = await _hubClient.GetRepoAsync(repoId, revision, ct).ConfigureAwait(false)
                     ?? throw new BaseCheckpointConfigException(BaseCheckpointConfigFailure.Unreachable, $"{repoId} could not be read from Hugging Face.");
        if (string.IsNullOrWhiteSpace(detail.Revision))
        {
            throw new BaseCheckpointConfigException(BaseCheckpointConfigFailure.Unreachable, $"Hugging Face did not report a commit for {repoId}, so its config cannot be pinned.");
        }

        var config = detail.Files.FirstOrDefault(static file => string.Equals(file.FileName, "config.json", StringComparison.Ordinal))
                     ?? throw new BaseCheckpointConfigException(BaseCheckpointConfigFailure.ConfigMissing, $"{repoId} has no config.json.");

        // An unsized file has no bound the transfer could be held to.
        if (config.SizeBytes is <= 0 or > BaseCheckpointConfigException.MaxConfigBytes)
        {
            throw new BaseCheckpointConfigException(BaseCheckpointConfigFailure.ConfigTooLarge,
                $"The config.json of {repoId} is over 1 MiB or of unknown size, so it is not fetched.");
        }

        return await DownloadAsync(new BaseCheckpointManifest
            {
                RepoId = detail.RepoId,
                Revision = detail.Revision,
                Files =
                [
                    new BaseCheckpointFile
                    {
                        Role = BaseCheckpointFileRole.Config,
                        FileName = config.FileName,
                        SizeBytes = config.SizeBytes,
                        Sha256 = config.Sha256
                    }
                ],
                TotalBytes = config.SizeBytes,
                License = detail.License,
                IsGated = detail.IsGated
            },
            destinationDirectory,
            progress: null,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Decides what a repo file is for, or <see langword="null" /> when fine-tuning does not need it.
    /// </summary>
    /// <remarks>
    ///     Everything not recognized is skipped on purpose: a base repo commonly also ships ONNX exports, GGUF quants,
    ///     PyTorch <c>.bin</c> duplicates of the same weights, and images, and downloading those would multiply the
    ///     transfer for nothing.
    /// </remarks>
    internal static BaseCheckpointFileRole? ClassifyFile(string fileName)
    {
        // Only root-level files are considered: subdirectories in these repos hold the alternative formats above.
        if (fileName.Contains('/', StringComparison.Ordinal) || fileName.Contains('\\', StringComparison.Ordinal))
        {
            return null;
        }

        if (fileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
        {
            return BaseCheckpointFileRole.Weights;
        }

        if (Array.Exists(ConfigFileNames, name => string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            return BaseCheckpointFileRole.Config;
        }

        return Array.Exists(TokenizerFileNames, name => string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            ? BaseCheckpointFileRole.Tokenizer
            : null;
    }

    private static bool IsRootPickleWeight(string fileName) =>
        !fileName.Contains('/', StringComparison.Ordinal)
        && Array.Exists(PickleWeightExtensions, extension => fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     Reuse requires a declared size that matches the file exactly.
    /// </summary>
    /// <remarks>
    ///     Without a declared size there is nothing to check a leftover against, and a truncated file would be
    ///     indistinguishable from a complete one. Length is deliberately the only check — hashing a 30 GB shard to avoid
    ///     re-downloading it costs a large fraction of the transfer it saves, and anything actually fetched is still
    ///     hash-verified by the download client.
    /// </remarks>
    private static bool TryReuseCompletedFile(string destinationPath, BaseCheckpointFile file, out long sizeBytes)
    {
        sizeBytes = 0;
        if (file.SizeBytes <= 0)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(destinationPath);
            if (!info.Exists || info.Length != file.SizeBytes)
            {
                return false;
            }

            sizeBytes = info.Length;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
