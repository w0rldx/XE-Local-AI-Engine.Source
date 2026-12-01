namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     Typed wrapper over the Hugging Face Hub REST list/tree endpoints feeding <see cref="HuggingFaceGgufDiscovery" />.
///     Anonymous for public listing; tolerant JSON parsing (Hub field variance) via <see cref="JsonDocument" />.
/// </summary>
/// <remarks>
///     Unknown fields are ignored, a missing optional field is never fatal, and tests exercise it via a stubbed <see cref="HttpMessageHandler" />.
///     Verified Hub facts: listing is <c>GET /api/models?filter=gguf&amp;sort=trendingScore&amp;limit=N&amp;full=true</c> (<c>sort</c> is one of
///     <c>trendingScore|downloads|likes|lastModified</c>), returning <c>id</c>, <c>gated</c> (<see langword="false" /> | <c>"auto"</c> | <c>"manual"</c>),
///     <c>downloads</c>, <c>likes</c>, <c>lastModified</c>, <c>siblings[].rfilename</c>; per-repo detail is <c>GET /api/models/{repo}?blobs=true</c>,
///     returning <c>sha</c> (resolved commit), <c>cardData.license</c> and <c>siblings[]</c> with <c>rfilename</c>, <c>size</c>, <c>blobId</c>, <c>lfs.sha256</c>/<c>lfs.size</c>.
/// </remarks>
internal sealed class HfHubClient
{
    /// <summary>The largest Hub JSON answer read; a repo listing with thousands of siblings stays far below it.</summary>
    internal const long MaxJsonBytes = 32L * 1024 * 1024;

    /// <summary>The longest a Hub JSON body may take to arrive in total, however steadily it trickles; the read-idle bound comes on top.</summary>
    internal static readonly TimeSpan MaxJsonReadTime = TimeSpan.FromMinutes(2);

    private readonly HttpClient _httpClient;
    private readonly ILogger<HfHubClient> _logger;
    private readonly HuggingFaceOptions _options;
    private readonly TtlCache<IReadOnlyList<HubModelSummary>> _searchCache;
    private readonly TtlCache<HubModelDetail?> _repoDetailCache;
    private readonly TimeProvider _timeProvider;

    public HfHubClient(HttpClient httpClient, HuggingFaceOptions options, ILogger<HfHubClient> logger, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _httpClient = httpClient;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider;
        _searchCache = new TtlCache<IReadOnlyList<HubModelSummary>>(timeProvider);
        _repoDetailCache = new TtlCache<HubModelDetail?>(timeProvider);
    }

    /// <summary>
    ///     Lists GGUF repos (<c>?filter=gguf</c>) sorted by popularity, returning the raw summaries the Hub exposes in
    ///     the listing.
    /// </summary>
    /// <remarks>
    ///     Per-file inspection (sizes, header metadata) happens later via <see cref="GetRepoAsync(string, CancellationToken)" />. Cached for
    ///     <see cref="HuggingFaceOptions.HubMetadataCacheTtl" />, keyed by the fully-built listing URL (sort/limit/search
    ///     all included), so repeated advisor refreshes with the same query reuse one fetch.
    /// </remarks>
    public Task<IReadOnlyList<HubModelSummary>> ListGgufModelsAsync(GgufSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        return ListModelsAsync(new HubListQuery
            {
                Filter = "gguf",
                Sort = MapSort(query.Sort),
                Limit = query.Limit,
                SearchText = query.SearchText
            },
            ct);
    }

    /// <summary>
    ///     Lists repos for an arbitrary Hub facet (<see cref="HubListQuery.Filter" /> tag and/or
    ///     <see cref="HubListQuery.PipelineTag" />) using the same listing shape, cache and parsing as the GGUF search.
    ///     Image-model discovery rides this with <c>pipeline_tag=text-to-image</c>; the GGUF lane keeps <c>filter=gguf</c>.
    /// </summary>
    public Task<IReadOnlyList<HubModelSummary>> ListModelsAsync(HubListQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var url = BuildListUrl(query);
        return _searchCache.GetOrAddAsync(url, _options.HubMetadataCacheTtl, token => FetchModelsAsync(url, token), ct);
    }

    private async Task<IReadOnlyList<HubModelSummary>> FetchModelsAsync(string url, CancellationToken ct)
    {
        using var document = await GetJsonAsync(url, "model listing", ct).ConfigureAwait(false);
        if (document is null)
        {
            return [];
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
        {
            _logger.LogWarning("Hugging Face Hub model listing was not a JSON array.");
            return [];
        }

        var summaries = new List<HubModelSummary>(root.GetArrayLength());
        foreach (var element in root.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var repoId = GetString(element, "id");
            if (string.IsNullOrWhiteSpace(repoId))
            {
                continue;
            }

            summaries.Add(new HubModelSummary
            {
                RepoId = repoId,
                IsGated = ParseGated(element),
                Downloads = GetInt64(element, "downloads") ?? 0L,
                Likes = (int)(GetInt64(element, "likes") ?? 0L),
                LastModified = GetDate(element, "lastModified") ?? DateTimeOffset.MinValue,
                // A listing carries cardData only when asked for it, but always the tags, so the license tag answers when cardData is absent.
                License = ExtractLicense(element) ?? ExtractLicenseTag(element),
                FileNames = ReadSiblingFileNames(element)
            });
        }

        return summaries;
    }

    /// <summary>
    ///     Fetches one repo's detail with per-file blob metadata (<c>?blobs=true</c>): resolved commit <c>sha</c>, gating,
    ///     license, and each sibling's filename/size/LFS sha256. Returns <see langword="null" /> on a non-success status.
    ///     Cached for <see cref="HuggingFaceOptions.HubMetadataCacheTtl" />, keyed by repo id.
    /// </summary>
    public Task<HubModelDetail?> GetRepoAsync(string repoId, CancellationToken ct) =>
        GetRepoAsync(repoId, revision: null, ct);

    /// <summary>
    ///     The same detail read at a specific commit, branch or tag —
    ///     <c>GET /api/models/{repo}/revision/{rev}?blobs=true</c>.
    /// </summary>
    /// <remarks>
    ///     A blank revision reads the default branch, which is what the two-argument overload asks for. The revision is
    ///     part of the cache key AND escaped into its own path segment: it is untrusted repo input, and a branch name
    ///     like <c>refs/pr/1</c> is one segment to the Hub, not three.
    /// </remarks>
    public Task<HubModelDetail?> GetRepoAsync(string repoId, string? revision, CancellationToken ct) =>
        GetRepoAsync(repoId, revision, refresh: false, ct);

    /// <summary>As <see cref="GetRepoAsync(string, string?, CancellationToken)" />; <paramref name="refresh" /> reads the Hub past the cache and stores its answer.</summary>
    public Task<HubModelDetail?> GetRepoAsync(string repoId, string? revision, bool refresh, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);

        // A malformed id names no repository: answer "not found" without sending the token anywhere. A valid id has no '@', so the cache key below is unambiguous.
        if (!HuggingFaceRepoId.IsValid(repoId))
        {
            return Task.FromResult<HubModelDetail?>(null);
        }

        var url = BuildRepoUrl(repoId, revision);
        var cacheKey = string.IsNullOrWhiteSpace(revision) ? repoId : $"{repoId}@{revision}";
        return _repoDetailCache.GetOrAddAsync(cacheKey, _options.HubMetadataCacheTtl, token => FetchRepoAsync(url, repoId, token), refresh, ct);
    }

    /// <summary>The default branch's detail read past the cache, so a pin names the commit the branch points at now.</summary>
    public Task<HubModelDetail?> GetRepoUncachedAsync(string repoId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);
        return HuggingFaceRepoId.IsValid(repoId)
            ? FetchRepoAsync(BuildRepoUrl(repoId, revision: null), repoId, ct)
            : Task.FromResult<HubModelDetail?>(null);
    }

    private string BuildRepoUrl(string repoId, string? revision)
    {
        var repoPath = HuggingFaceRepoId.EscapePath(repoId);
        return string.IsNullOrWhiteSpace(revision)
            ? $"{TrimBase(_options.HubBaseUrl)}/api/models/{repoPath}?blobs=true"
            : $"{TrimBase(_options.HubBaseUrl)}/api/models/{repoPath}/revision/{Uri.EscapeDataString(revision)}?blobs=true";
    }

    private async Task<HubModelDetail?> FetchRepoAsync(string url, string repoId, CancellationToken ct)
    {
        using var document = await GetJsonAsync(url, "repo inspection", ct).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            _logger.LogWarning("Hugging Face Hub repo detail was not a JSON object.");
            return null;
        }

        var files = new List<HubRepoFile>();
        if (root.TryGetProperty("siblings", out var siblings) && siblings.ValueKind == JsonValueKind.Array)
        {
            foreach (var sibling in siblings.EnumerateArray())
            {
                if (sibling.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var fileName = GetString(sibling, "rfilename");
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                // LFS metadata is the reliable size/hash source for GGUF blobs; the top-level size is a fallback.
                long? lfsSize = null;
                string? sha256 = null;
                if (sibling.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object)
                {
                    lfsSize = GetInt64(lfs, "size");
                    sha256 = GetString(lfs, "sha256");
                }

                var size = lfsSize ?? GetInt64(sibling, "size") ?? 0L;
                files.Add(new HubRepoFile
                {
                    FileName = fileName,
                    SizeBytes = size,
                    Sha256 = sha256
                });
            }
        }

        var canonicalId = GetString(root, "id");
        return new HubModelDetail
        {
            RepoId = canonicalId ?? repoId,
            CanonicalId = canonicalId,
            IsPrivate = root.TryGetProperty("private", out var isPrivate) && isPrivate.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? isPrivate.GetBoolean()
                : null,
            IsGated = ParseGated(root),
            License = ExtractLicense(root),
            LicenseTag = ExtractLicenseTag(root),
            Revision = GetString(root, "sha") ?? string.Empty,
            Files = files,
            Downloads = GetInt64(root, "downloads") ?? 0L,
            Likes = (int)(GetInt64(root, "likes") ?? 0L),
            LastModified = GetDate(root, "lastModified") ?? DateTimeOffset.MinValue
        };
    }

    /// <summary>
    ///     Reads one Hub JSON document, refusing a body over <see cref="MaxJsonBytes" /> (declared or streamed) as an
    ///     unreadable answer instead of buffering it.
    /// </summary>
    private async Task<JsonDocument?> GetJsonAsync(string url, string context, CancellationToken ct)
    {
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("Hugging Face Hub {Context} returned 404.", context);
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Hugging Face Hub {Context} returned {StatusCode}.", context, (int)response.StatusCode);
            return null;
        }

        if (response.Content.Headers.ContentLength > MaxJsonBytes)
        {
            _logger.LogWarning("Hugging Face Hub {Context} response declares more than {MaxBytes} bytes and was not read.", context, MaxJsonBytes);
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var body = await ReadAtMostAsync(stream, MaxJsonBytes, TimeSpan.FromSeconds(_options.DownloadReadIdleTimeoutSeconds), _timeProvider, ct).ConfigureAwait(false);
        if (body is null)
        {
            _logger.LogWarning("Hugging Face Hub {Context} response is longer than {MaxBytes} bytes and was dropped.", context, MaxJsonBytes);
            return null;
        }

        try
        {
            // The document keeps the buffer itself alive; disposing the stream around it does not release the array.
            return JsonDocument.Parse(body.GetBuffer().AsMemory(start: 0, (int)body.Length));
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse Hugging Face Hub {Context} response.", context);
            return null;
        }
    }

    // The whole body when it is at most limit bytes; null once it passes the limit, so a hostile body never sits in memory.
    // A body stalled past the read-idle bound (none when <= 0) or still arriving after MaxJsonReadTime fails; the client bounds the headers.
    private static async Task<MemoryStream?> ReadAtMostAsync(Stream source, long limit, TimeSpan readIdleTimeout, TimeProvider time, CancellationToken ct)
    {
        var body = new MemoryStream();
        var buffer = new byte[81920];
        var started = time.GetTimestamp();
        // One source carries both bounds: each read gets the read-idle window or the time left overall, whichever is shorter.
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            int read;
            try
            {
                var left = MaxJsonReadTime - time.GetElapsedTime(started);
                if (left <= TimeSpan.Zero)
                {
                    await bound.CancelAsync().ConfigureAwait(false);
                }
                else
                {
                    bound.CancelAfter(readIdleTimeout > TimeSpan.Zero && readIdleTimeout < left ? readIdleTimeout : left);
                }

                bound.Token.ThrowIfCancellationRequested();
                read = await source.ReadAsync(buffer, bound.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                throw new HttpRequestException("The Hugging Face Hub answer stalled or took too long to arrive.", exception);
            }
            catch (IOException exception)
            {
                // A connection dropped after the headers is a request failure the callers already handle, unless the caller gave up.
                await body.DisposeAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                throw new HttpRequestException("The connection to the Hugging Face Hub dropped while its answer was read.", exception);
            }

            if (read == 0)
            {
                return body;
            }

            if (body.Length + read > limit)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            await body.WriteAsync(buffer.AsMemory(start: 0, read), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Maps the GGUF sort enum onto the Hub's <c>sort</c> query token.</summary>
    private static string MapSort(GgufSearchSort sort)
    {
        return sort switch
        {
            GgufSearchSort.Likes => "likes",
            GgufSearchSort.LastModified => "lastModified",
            GgufSearchSort.Downloads => "downloads",
            // Trending (the default): Hugging Face's recency-weighted popularity (the Hub "Trending" ranking). Lifetime
            // downloads is age-biased and surfaces years-old repos; trendingScore reflects current download/like velocity.
            _ => "trendingScore"
        };
    }

    private string BuildListUrl(HubListQuery query)
    {
        var limit = Math.Clamp(query.Limit, min: 1, max: 100);
        var builder = new StringBuilder();
        builder.Append(TrimBase(_options.HubBaseUrl));
        builder.Append("/api/models?");
        // filter=<tag> (tag-based) NOT library=<tag> — community repos (bartowski/unsloth) report library_name "None" and would be under-matched by library=. pipeline_tag narrows by TASK
        // (text-to-image), which makes image discovery return diffusion repos instead of every GGUF on the Hub. Emitted before the shared parameters so the GGUF listing URL keeps its pinned shape.
        if (!string.IsNullOrWhiteSpace(query.Filter))
        {
            builder.Append("filter=");
            builder.Append(Uri.EscapeDataString(query.Filter));
            builder.Append('&');
        }

        if (!string.IsNullOrWhiteSpace(query.PipelineTag))
        {
            builder.Append("pipeline_tag=");
            builder.Append(Uri.EscapeDataString(query.PipelineTag));
            builder.Append('&');
        }

        // direction=-1 makes the popularity sort explicitly descending.
        builder.Append("full=true&direction=-1&sort=");
        builder.Append(query.Sort);
        builder.Append("&limit=");
        builder.Append(limit.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            builder.Append("&search=");
            builder.Append(Uri.EscapeDataString(query.SearchText));
        }

        return builder.ToString();
    }

    private static IReadOnlyList<string> ReadSiblingFileNames(JsonElement model)
    {
        if (!model.TryGetProperty("siblings", out var siblings) || siblings.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var names = new List<string>(siblings.GetArrayLength());
        foreach (var sibling in siblings.EnumerateArray())
        {
            if (sibling.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = GetString(sibling, "rfilename");
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static bool ParseGated(JsonElement model)
    {
        // HF returns false | "auto" | "manual"; anything other than literal false / "false" means access is gated.
        if (!model.TryGetProperty("gated", out var gated))
        {
            return false;
        }

        return gated.ValueKind switch
        {
            JsonValueKind.False => false,
            JsonValueKind.True => true,
            JsonValueKind.String => !string.Equals(gated.GetString(), "false", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static string? ExtractLicense(JsonElement model)
    {
        if (model.TryGetProperty("cardData", out var card) &&
            card.ValueKind == JsonValueKind.Object &&
            card.TryGetProperty("license", out var license) &&
            license.ValueKind == JsonValueKind.String)
        {
            return license.GetString();
        }

        return null;
    }

    private static string? ExtractLicenseTag(JsonElement model)
    {
        if (!model.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return tags.EnumerateArray()
                   .Where(static tag => tag.ValueKind == JsonValueKind.String)
                   .Select(static tag => tag.GetString()!)
                   .Where(static tag => tag.StartsWith("license:", StringComparison.Ordinal) && tag.Length > "license:".Length)
                   .Select(static tag => tag["license:".Length..])
                   .FirstOrDefault();
    }

    private static string? GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static long? GetInt64(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt64(out var number)
            ? number
            : null;
    }

    private static DateTimeOffset? GetDate(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String &&
               value.TryGetDateTimeOffset(out var date)
            ? date
            : null;
    }

    private static string TrimBase(string baseUrl)
    {
        return baseUrl.TrimEnd('/');
    }
}
