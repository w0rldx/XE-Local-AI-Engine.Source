namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     <see cref="IHuggingFaceGgufDiscovery" /> over <see cref="HfHubClient" /> + <see cref="GgufHeaderReader" />: searches GGUF repos
///     by the requested order (trending by default; filtering out repos with no usable <c>.gguf</c>) and inspects a single repo's actual
///     files, populating per-file quant/size/integrity + GGUF header metadata.
/// </summary>
/// <remarks>
///     Each summary is tagged with a soft <see cref="GgufPublisherTrust" /> publisher-trust flag (never an exclusion gate). Two companion
///     families are handled: an <c>mmproj</c> projector is dropped outright (<see cref="IsProjectorFile" />), while a speculative-decoding
///     drafter is KEPT but re-identified (<see cref="GgufDraftModel" />) — a real, downloadable file the <c>draft-*</c> modes need that is
///     just not a base-model quant.
/// </remarks>
internal sealed partial class HuggingFaceGgufDiscovery : IHuggingFaceGgufDiscovery
{
    private const string GgufExtension = ".gguf";
    private readonly GgufHeaderReader _headerReader;

    private readonly HfHubClient _hubClient;
    private readonly ILogger<HuggingFaceGgufDiscovery> _logger;
    private readonly HuggingFaceOptions _options;

    public HuggingFaceGgufDiscovery(HfHubClient hubClient,
        GgufHeaderReader headerReader,
        HuggingFaceOptions options,
        ILogger<HuggingFaceGgufDiscovery> logger)
    {
        ArgumentNullException.ThrowIfNull(hubClient);
        ArgumentNullException.ThrowIfNull(headerReader);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _hubClient = hubClient;
        _headerReader = headerReader;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GgufRepoSummary>> SearchAsync(GgufSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var models = await _hubClient.ListGgufModelsAsync(query, ct).ConfigureAwait(false);

        var summaries = new List<GgufRepoSummary>(models.Count);
        foreach (var model in models)
        {
            // A usable repo has at least one .gguf whose filename yields a recognizable quant token.
            var hasUsableGguf = model.FileNames.Any(IsUsableGgufFile);
            if (!hasUsableGguf)
            {
                continue;
            }

            summaries.Add(new GgufRepoSummary
            {
                RepoId = model.RepoId,
                IsGated = model.IsGated,
                Downloads = model.Downloads,
                Likes = model.Likes,
                LastModified = model.LastModified,
                License = model.License,
                HasUsableGguf = true,
                IsSplitOnly = !model.FileNames.Any(static name => IsUsableGgufFile(name) && !ShardSuffixRegex().IsMatch(name)),
                IsTrustedPublisher = GgufPublisherTrust.IsTrustedPublisher(model.RepoId)
            });
        }

        return summaries;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Header reads remain eager because the model-fit advisor's quant-ladder walk (<c>GgufFileSelector.SelectBestFit</c>) needs
    ///     header-only fields such as block/head counts and embedding length for <c>MemoryFitEstimator.Estimate</c>. Ranking from file
    ///     name and size alone would change fits-the-budget verdicts. Two steps: an early-stop read per file, then one complete read
    ///     per architecture signature (<see cref="CompletePartialHeadersAsync" />), both bounded and TTL-cached.
    /// </remarks>
    public Task<GgufRepoDetail> InspectRepoAsync(string repoId, CancellationToken ct)
    {
        return InspectCoreAsync(repoId, revision: null, includeHeaderMetadata: true, ct);
    }

    /// <inheritdoc />
    public Task<GgufRepoDetail> ListRepoFilesAsync(string repoId, CancellationToken ct)
    {
        return ListRepoFilesAsync(repoId, revision: null, ct);
    }

    /// <inheritdoc />
    public Task<GgufRepoDetail> ListRepoFilesAsync(string repoId, string? revision, CancellationToken ct)
    {
        return InspectCoreAsync(repoId, revision, includeHeaderMetadata: false, ct);
    }

    /// <summary>
    ///     Shared enumeration: lists a repo's usable, non-projector <c>.gguf</c> files, reading each file's GGUF header
    ///     (a per-file HTTP range request) only when <paramref name="includeHeaderMetadata" /> is set.
    /// </summary>
    /// <remarks>
    ///     The header-free path backs interactive surfaces (the quant picker) that need only quant + size, avoiding N range reads. When
    ///     headers ARE requested they are fetched with bounded concurrency (<see cref="ReadHeadersAsync" />) rather than one at a time —
    ///     a repo can ship 10-25 quant variants, and the header reads are independent per-file range requests with no ordering dependency.
    /// </remarks>
    private async Task<GgufRepoDetail> InspectCoreAsync(string repoId, string? revision, bool includeHeaderMetadata, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);

        // A pinned listing authorises an add or a retry: its owner is read fresh, since a commit's files never change but its repository's owner can.
        var detail = await _hubClient.GetRepoAsync(repoId, revision, refresh: revision is not null, ct).ConfigureAwait(false);
        if (detail is null)
        {
            return new GgufRepoDetail
            {
                RepoId = repoId,
                IsGated = false,
                License = null,
                Files = []
            };
        }

        var usable = new List<UsableFile>();
        foreach (var file in detail.Files)
        {
            // Single source of truth for "selectable model file": a real .gguf, not an mmproj projector companion, with a containment-safe path and a recognizable quant token. Gating on the same
            // predicate browse uses keeps the picker from drifting from search/fit (a single unusable file is skipped, never repo-dropping).
            if (!IsUsableGgufFile(file.FileName) || GgufQuantParser.ParseOrNull(file.FileName) is not { } quant)
            {
                _logger.LogDebug("Skipping a non-usable .gguf file during repo inspection.");
                continue;
            }

            // The quant is re-parsed to capture the token (IsUsableGgufFile already requires a parseable one). A drafter (an "MTP/" companion) parses to the SAME token as the base weights it
            // drafts for, so its quant is marked (Q8_0 → MTP-Q8_0): otherwise the quant list carries the label twice, for a 0.4 GB drafter and the 11.8 GB model, both mapping to one key.
            usable.Add(new UsableFile(file, GgufDraftModel.IsDraftFile(file.FileName) ? GgufDraftModel.MarkQuant(quant) : quant));
        }

        usable = GroupShards(usable);

        GgufHeaderMetadata[]? headers = null;
        if (includeHeaderMetadata)
        {
            headers = await ReadHeadersAsync(detail.RepoId, detail.Revision, usable, ct).ConfigureAwait(false);
            await CompletePartialHeadersAsync(detail.RepoId, detail.Revision, usable, headers, ct).ConfigureAwait(false);
        }

        var files = new List<GgufRepoFile>(usable.Count);
        for (var i = 0; i < usable.Count; i++)
        {
            var (file, quant, isSplit) = usable[i];
            var header = headers?[i];

            files.Add(new GgufRepoFile
            {
                FileName = file.FileName,
                Quant = quant,
                SizeBytes = file.SizeBytes,
                Sha256 = file.Sha256,
                Revision = detail.Revision,
                IsSplit = isSplit,
                Architecture = header?.Architecture,
                QuantType = header?.QuantType,
                ParamCount = header?.ParamCount,
                BlockCount = header?.BlockCount,
                AttentionHeadCount = header?.AttentionHeadCount,
                AttentionHeadCountKV = header?.AttentionHeadCountKV,
                TotalKvHeads = header?.TotalKvHeads,
                EmbeddingLength = header?.EmbeddingLength,
                ContextLength = header?.ContextLength,
                ExpertCount = header?.ExpertCount,
                ExpertUsedCount = header?.ExpertUsedCount,
                AttentionKeyLength = header?.AttentionKeyLength,
                AttentionValueLength = header?.AttentionValueLength,
                SlidingWindow = header?.SlidingWindow,
                SlidingWindowPattern = header?.SlidingWindowPattern,
                AttentionKeyLengthMla = header?.AttentionKeyLengthMla,
                AttentionValueLengthMla = header?.AttentionValueLengthMla,
                FullAttentionInterval = header?.FullAttentionInterval
            });
        }

        return new GgufRepoDetail
        {
            RepoId = detail.RepoId,
            CanonicalId = detail.CanonicalId,
            IsGated = detail.IsGated,
            License = detail.License,
            Files = files
        };
    }

    /// <inheritdoc />
    public Task<GgufProjectorFile?> FindProjectorAsync(string repoId, CancellationToken ct)
    {
        return FindProjectorAsync(repoId, revision: null, ct);
    }

    /// <inheritdoc />
    public async Task<GgufProjectorFile?> FindProjectorAsync(string repoId, string? revision, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);

        var detail = await _hubClient.GetRepoAsync(repoId, revision, ct).ConfigureAwait(false);
        if (detail is null)
        {
            return null;
        }

        // A vision repo ships one or more mmproj projector companions (excluded from the selectable-file listings). Pick the highest-precision one — F32 over F16/BF16 — tie-broken by the larger file
        // (higher precision is larger), then by path, so a reordered listing picks the same file. Path safety is enforced before the store downloads it.
        var projector = detail.Files
                              .Where(file => IsProjectorFile(file.FileName)
                                             && IsGgufFileName(file.FileName)
                                             // One part of a split projector is not the projector: with only split ones the weight installs alone.
                                             && !ShardSuffixRegex().IsMatch(file.FileName)
                                             && GgufFilePath.IsSafeRelativePath(file.FileName))
                              .OrderByDescending(file => ProjectorPrecisionRank(file.FileName))
                              .ThenByDescending(file => file.SizeBytes)
                              .ThenBy(file => file.FileName, StringComparer.Ordinal)
                              .FirstOrDefault();

        return projector is null
            ? null
            : new GgufProjectorFile
            {
                FileName = projector.FileName,
                SizeBytes = projector.SizeBytes,
                Sha256 = projector.Sha256,
                Revision = detail.Revision
            };
    }

    // Ranks a projector filename by encoder precision (higher = preferred): F32 > F16/BF16 > everything else. The markers are matched case-insensitively anywhere in the name (mmproj-F16.gguf,
    // mmproj-model-f32.gguf, …). Ties fall through to size in FindProjectorAsync.
    private static int ProjectorPrecisionRank(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (name.Contains("f32", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (name.Contains("f16", StringComparison.OrdinalIgnoreCase) || name.Contains("bf16", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    // Reads every usable file's GGUF header with at most HeaderReadConcurrency in flight at once, preserving the
    // input order in the returned array (index i is usable[i]'s header) so the caller can zip them back together.
    private async Task<GgufHeaderMetadata[]> ReadHeadersAsync(string repoId,
        string revision,
        IReadOnlyList<UsableFile> usable,
        CancellationToken ct)
    {
        var results = new GgufHeaderMetadata[usable.Count];
        var concurrency = Math.Max(val1: 1, _options.HeaderReadConcurrency);
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var reads = usable.Select(async (entry, index) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                results[index] = await _headerReader.ReadHeaderAsync(repoId, entry.File.FileName, revision, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(reads).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    ///     Second step of the header read: for each architecture signature among the early-stopped (partial) headers,
    ///     reads the smallest file's whole header once and uses it to fill the fields each file of that signature lacks.
    /// </summary>
    /// <remarks>
    ///     Keys a tool appended after the tokenizer are recovered without paying the vocabulary once per quant. The
    ///     complete header is used only when its own signature matches; a failed or mismatched read leaves the group's
    ///     partial metadata. A file's own non-null values and <see cref="GgufHeaderMetadata.QuantType" /> always win.
    /// </remarks>
    private async Task CompletePartialHeadersAsync(string repoId,
        string revision,
        IReadOnlyList<UsableFile> usable,
        GgufHeaderMetadata[] headers,
        CancellationToken ct)
    {
        var groups = Enumerable.Range(start: 0, usable.Count)
                               .Where(i => headers[i].IsPartial)
                               .GroupBy(i => Signature(headers[i]))
                               .ToList();
        if (groups.Count == 0)
        {
            return;
        }

        var concurrency = Math.Max(val1: 1, _options.HeaderReadConcurrency);
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var reads = groups.Select(async group =>
        {
            var smallest = group.OrderBy(i => usable[i].File.SizeBytes).ThenBy(i => usable[i].File.FileName, StringComparer.Ordinal).First();
            GgufHeaderMetadata complete;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                complete = await _headerReader.ReadCompleteHeaderAsync(repoId, usable[smallest].File.FileName, revision, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }

            if (Signature(complete) != group.Key)
            {
                return;
            }

            foreach (var i in group)
            {
                headers[i] = FillMissing(headers[i], complete);
            }
        });

        await Task.WhenAll(reads).ConfigureAwait(false);
    }

    // A file keeps every value its own early read found; the representative's complete read only fills the gaps (a key
    // after the tokenizer). Not partial any more: the completion step ran for it.
    internal static GgufHeaderMetadata FillMissing(GgufHeaderMetadata own, GgufHeaderMetadata complete)
    {
        return new GgufHeaderMetadata
        {
            IsPartial = false,
            Architecture = own.Architecture ?? complete.Architecture,
            QuantType = own.QuantType,
            ParamCount = own.ParamCount ?? complete.ParamCount,
            SizeLabel = own.SizeLabel ?? complete.SizeLabel,
            BlockCount = own.BlockCount ?? complete.BlockCount,
            AttentionHeadCount = own.AttentionHeadCount ?? complete.AttentionHeadCount,
            AttentionHeadCountKV = own.AttentionHeadCountKV ?? complete.AttentionHeadCountKV,
            TotalKvHeads = own.TotalKvHeads ?? complete.TotalKvHeads,
            EmbeddingLength = own.EmbeddingLength ?? complete.EmbeddingLength,
            ContextLength = own.ContextLength ?? complete.ContextLength,
            ChatTemplate = own.ChatTemplate ?? complete.ChatTemplate,
            ExpertCount = own.ExpertCount ?? complete.ExpertCount,
            ExpertUsedCount = own.ExpertUsedCount ?? complete.ExpertUsedCount,
            AttentionKeyLength = own.AttentionKeyLength ?? complete.AttentionKeyLength,
            AttentionValueLength = own.AttentionValueLength ?? complete.AttentionValueLength,
            SlidingWindow = own.SlidingWindow ?? complete.SlidingWindow,
            SlidingWindowPattern = own.SlidingWindowPattern ?? complete.SlidingWindowPattern,
            AttentionKeyLengthMla = own.AttentionKeyLengthMla ?? complete.AttentionKeyLengthMla,
            AttentionValueLengthMla = own.AttentionValueLengthMla ?? complete.AttentionValueLengthMla,
            FullAttentionInterval = own.FullAttentionInterval ?? complete.FullAttentionInterval,
            DecisionType = own.DecisionType ?? complete.DecisionType,
            PoolingType = own.PoolingType ?? complete.PoolingType
        };
    }

    private static HeaderSignature Signature(GgufHeaderMetadata header)
    {
        return new HeaderSignature(header.Architecture, header.BlockCount, header.EmbeddingLength, header.AttentionHeadCount, header.AttentionHeadCountKV, header.TotalKvHeads);
    }

    private readonly record struct HeaderSignature(string? Architecture, long? BlockCount, long? EmbeddingLength, long? HeadCount, long? HeadCountKv, long? TotalKvHeads);

    /// <summary>
    ///     llama.cpp's split-GGUF naming convention for a model too large for one file:
    ///     <c>&lt;base&gt;-00001-of-00003.gguf</c>.
    /// </summary>
    /// <remarks>
    ///     Only the FIRST split carries the full GGUF metadata header (architecture, context length, etc.); later splits are raw
    ///     tensor-data continuations with no header of their own and are never independently loadable. Verified against
    ///     Qwen/Qwen2.5-Coder-14B-Instruct-GGUF, which ships Q4_K_M as two splits (8.0GB + 0.99GB): treating them as independent
    ///     candidates lets the advisor pick the 0.99GB second split alone and under-estimate a 14B model's footprint at ~1.8GB.
    /// </remarks>
    [GeneratedRegex(@"^(?<base>.+)-(?<part>\d{5})-of-(?<total>\d{5})\.gguf$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex ShardSuffixRegex();

    /// <summary>
    ///     Collapses each split-GGUF group into ONE candidate — representative the lowest-numbered split, size the sum
    ///     of every split in the group — leaving non-split files untouched.
    /// </summary>
    /// <remarks>
    ///     A split group is dropped entirely when a merged single-file variant of the same quant is also present (dedupe by quant, prefer
    ///     the non-sharded file). Applied once, right after usability filtering, so every consumer of <see cref="GgufRepoFile" /> —
    ///     <see cref="ListRepoFilesAsync(string, CancellationToken)" />, <see cref="InspectRepoAsync" />, and through them the advisor and the model catalog — sees
    ///     one candidate per logical model+quant, never a bare, unloadable split fragment.
    /// </remarks>
    private static List<UsableFile> GroupShards(List<UsableFile> usable)
    {
        var plain = new List<UsableFile>();
        var shardGroups = new Dictionary<string, List<ShardCandidate>>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in usable)
        {
            var match = ShardSuffixRegex().Match(entry.File.FileName);
            if (!match.Success)
            {
                plain.Add(entry);
                continue;
            }

            var baseName = match.Groups["base"].Value;
            if (!shardGroups.TryGetValue(baseName, out var group))
            {
                group = [];
                shardGroups[baseName] = group;
            }

            group.Add(new ShardCandidate
            {
                File = entry.File,
                Quant = entry.Quant,
                Part = match.Groups["part"].Value
            });
        }

        if (shardGroups.Count == 0)
        {
            return usable;
        }

        // Fixed-width (5-digit) zero-padded part numbers sort correctly under ordinal string comparison, so no
        // int.Parse is needed to find the lowest-numbered (first) split.
        var plainQuants = plain.Select(static p => p.Quant).ToHashSet(StringComparer.Ordinal);
        var result = new List<UsableFile>(plain.Count + shardGroups.Count);
        result.AddRange(plain);

        foreach (var group in shardGroups.Values)
        {
            var representative = group.OrderBy(static g => g.Part, StringComparer.Ordinal).First();
            if (plainQuants.Contains(representative.Quant))
            {
                // A merged single-file variant of the same quant already exists — prefer it, drop the split group.
                continue;
            }

            var totalSize = group.Sum(static g => g.File.SizeBytes);
            result.Add(new UsableFile(representative.File with
            {
                SizeBytes = totalSize
            }, representative.Quant, IsSplit: true));
        }

        return result;
    }

    /// <summary>Refuses a split-GGUF candidate before any byte moves.</summary>
    /// <remarks>
    ///     <see cref="GroupShards" /> lists a split-only quant as its first split with the summed size, so search and fit see the
    ///     whole model; an install fetches and registers exactly one file, and the first split alone is not the model.
    /// </remarks>
    /// <exception cref="HuggingFaceDownloadException">The file is one split of a multi-file GGUF.</exception>
    internal static void EnsureSingleFile(string fileName)
    {
        if (ShardSuffixRegex().IsMatch(fileName))
        {
            throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.NotFound,
                "This quantization is published only as a split GGUF (several files), which this node cannot install. Choose another quantization.");
        }
    }

    private static bool IsUsableGgufFile(string fileName)
    {
        return IsGgufFileName(fileName)
               && !IsProjectorFile(fileName)
               && GgufFilePath.IsSafeRelativePath(fileName)
               && GgufQuantParser.ParseOrNull(fileName) is not null;
    }

    private static bool IsGgufFileName(string fileName)
    {
        return fileName.EndsWith(GgufExtension, StringComparison.OrdinalIgnoreCase);
    }

    // HF/Unsloth multimodal projector companions are named like "mmproj-F16.gguf" / "*-mmproj-*.gguf". They are
    // matched anywhere in the file name (case-insensitive); no real quantized weight file carries the "mmproj" token.
    private static bool IsProjectorFile(string fileName)
    {
        return Path.GetFileName(fileName).Contains("mmproj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A selectable repo file paired with the quant token parsed from its name.</summary>
    private sealed record UsableFile(HubRepoFile File, string Quant, bool IsSplit = false);

    /// <summary>One split of a sharded GGUF: a <see cref="UsableFile" /> plus its zero-padded part number.</summary>
    private sealed record ShardCandidate
    {
        public required HubRepoFile File { get; init; }

        public required string Quant { get; init; }

        public required string Part { get; init; }
    }
}
