namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     <see cref="ILlamaCppReleaseCatalog" /> over the live <c>ggml-org/llama.cpp</c> GitHub Releases REST API.
/// </summary>
/// <remarks>
///     A singleton holding an in-memory ETag cache keyed by request URL, each entry storing the last <c>ETag</c> and
///     the parsed release payload: conditional <c>If-None-Match</c> requests turn a <c>304 Not Modified</c> into a free,
///     uncounted reuse of that parse, and any other 2xx refreshes it. GitHub requires a <c>User-Agent</c>, sent on every
///     request; calls are unauthenticated, so 60 per hour per IP. A <c>403</c>/<c>429</c> carrying a rate-limit marker
///     reads as a sanitized "rate-limited" and a network failure as "offline" — the catalog never blocks or throws.
/// </remarks>
public sealed partial class GitHubLlamaCppReleaseCatalog : ILlamaCppReleaseCatalog
{
    private const string Owner = "ggml-org";
    private const string Repo = "llama.cpp";
    private const string ApiBase = "https://api.github.com";
    private const string UserAgent = "XE-Local-AI-Engine-runtime-updater";

    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    private readonly ConcurrentDictionary<string, CachedRelease> _cache = new(StringComparer.Ordinal);
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the catalog over the injected download/API <see cref="HttpClient" /> and the ambient clock.</summary>
    public GitHubLlamaCppReleaseCatalog(HttpClient httpClient, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>
    ///     The most recent rate-limit reset hint (UTC) observed, or <see langword="null" /> when not rate-limited. Lets a
    ///     caller surface a "try later" window without the catalog blocking. Best-effort, last-write-wins.
    /// </summary>
    public DateTimeOffset? RateLimitResetUtc { get; private set; }

    /// <inheritdoc />
    public long? CachedBytes(string tag, OSPlatform os, Architecture arch, GpuVariant variant)
    {
        if (!_cache.TryGetValue($"{ApiBase}/repos/{Owner}/{Repo}/releases/tags/{tag}", out var cached)
            || cached.Release is not { Assets: { } assets } release || release.TagName != tag || release.Draft
            || MatchAsset(assets, tag, os, arch, variant) is not { } main)
        {
            return null;
        }

        if (variant != GpuVariant.Cuda)
        {
            return main.Size;
        }

        var name = LlamaCppReleasePins.DeriveCudartAssetName(main.Name);
        var companion = assets.Where(asset => asset.Name == name && NormalizeDigest(asset.Digest) is not null).Take(2).ToArray();
        return companion is [{ Size: > 0 and <= LlamaCppArchiveDownloader.MaxDownloadBytes }] ? main.Size + companion[0].Size : null;
    }

    public async Task<LlamaCppReleaseResult> ResolveRecommendedAsync(string recommendedTag, CancellationToken ct)
    {
        if (!IsValidTag(recommendedTag))
        {
            return LlamaCppReleaseResult.NotFound();
        }

        var (release, signal) = await GetReleaseByTagAsync(recommendedTag, ct).ConfigureAwait(false);
        if (signal is not null)
        {
            return signal;
        }

        return string.Equals(release?.TagName, recommendedTag, StringComparison.Ordinal)
            ? LlamaCppReleaseResult.ForTag(recommendedTag)
            : LlamaCppReleaseResult.NotFound();
    }

    /// <inheritdoc />
    public async Task<LlamaCppReleaseResult> ResolveUpstreamLatestAsync(CancellationToken ct)
    {
        var requestUrl = $"{ApiBase}/repos/{Owner}/{Repo}/releases/latest";
        var (release, signal) = await GetReleaseAsync(requestUrl, ct).ConfigureAwait(false);
        if (signal is not null)
        {
            return signal;
        }

        if (release is not { Draft: false, Prerelease: false, TagName: { } tag })
        {
            return LlamaCppReleaseResult.NotFound();
        }

        if (IsValidTag(tag))
        {
            return LlamaCppReleaseResult.ForTag(tag);
        }

        if (!StableTagRegex().IsMatch(tag)
            || release.Assets is not [{ Name: "nightly-tag.txt", Size: > 0 and <= 32 } pointer]
            || NormalizeDigest(pointer.Digest) is not { } digest
            || pointer.BrowserDownloadUrl != $"https://github.com/{Owner}/{Repo}/releases/download/{tag}/nightly-tag.txt")
        {
            return LlamaCppReleaseResult.NotFound();
        }

        return await ResolveStablePointerAsync(tag, pointer, digest, ct).ConfigureAwait(false);
    }

    private async Task<LlamaCppReleaseResult> ResolveStablePointerAsync(string stable, GitHubAsset pointer, string digest, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, pointer.BrowserDownloadUrl);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRateLimited(response))
            {
                return BackOff(response);
            }

            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(pointer.Size, ct).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var tag = Encoding.ASCII.GetString(bytes);
            if (tag.EndsWith('\n'))
            {
                tag = tag[..^1];
            }

            if (bytes.Length != pointer.Size || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest, StringComparison.OrdinalIgnoreCase)
                                             || !IsValidTag(tag))
            {
                return LlamaCppReleaseResult.NotFound();
            }

            // The releases API's target_commitish can be a branch. Resolve both immutable commit ids instead.
            var (release, failure) = await GetReleaseByTagAsync(tag, ct).ConfigureAwait(false);
            if (failure is not null || release is not { Assets.Count: > 0 } || release.TagName != tag)
            {
                return failure ?? LlamaCppReleaseResult.NotFound();
            }

            var (first, error) = await GetReleaseAsync($"{ApiBase}/repos/{Owner}/{Repo}/commits/{stable}", ct).ConfigureAwait(false);
            if (error is not null || first?.Sha is not { Length: 40 } sha || !sha.All(Uri.IsHexDigit))
            {
                return error ?? LlamaCppReleaseResult.NotFound();
            }

            var (second, signal) = await GetReleaseAsync($"{ApiBase}/repos/{Owner}/{Repo}/commits/{tag}", ct).ConfigureAwait(false);
            return signal ?? (second?.Sha == sha ? LlamaCppReleaseResult.ForTag(tag) : LlamaCppReleaseResult.NotFound());
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return LlamaCppReleaseResult.Offline();
        }
    }

    private LlamaCppReleaseResult BackOff(HttpResponseMessage response)
    {
        var now = _timeProvider.GetUtcNow();
        RateLimitResetUtc = ReadRateLimitReset(response, now) ?? now.AddMinutes(1);
        return LlamaCppReleaseResult.RateLimited();
    }

    /// <inheritdoc />
    public async Task<LlamaCppReleaseResult> ResolveAssetAsync(string tag, OSPlatform os, Architecture arch, GpuVariant variant, CancellationToken ct)
    {
        if (!IsValidTag(tag))
        {
            return LlamaCppReleaseResult.NotFound();
        }

        var (release, signal) = await GetReleaseByTagAsync(tag, ct).ConfigureAwait(false);
        if (signal is not null)
        {
            return signal;
        }

        if (release?.Assets is not { Count: > 0 } assets || release.TagName != tag || release.Draft)
        {
            return LlamaCppReleaseResult.NotFound();
        }

        var matched = MatchAsset(assets, tag, os, arch, variant);
        if (matched is null)
        {
            return LlamaCppReleaseResult.NotFound();
        }

        return LlamaCppReleaseResult.ForAsset(release.TagName ?? tag, matched);
    }

    /// <inheritdoc />
    public async Task<LlamaCppReleaseResult> ResolveCompanionAssetAsync(string tag, string assetName, CancellationToken ct)
    {
        if (!IsValidTag(tag) || !IsValidAssetName(assetName))
        {
            return LlamaCppReleaseResult.NotFound();
        }

        var (release, signal) = await GetReleaseByTagAsync(tag, ct).ConfigureAwait(false);
        if (signal is not null)
        {
            return signal;
        }

        if (release?.Assets is not { Count: > 0 } assets || release.TagName != tag || release.Draft)
        {
            return LlamaCppReleaseResult.NotFound();
        }

        // Exact name match only — a companion archive has a known, derived name (no token/version fuzzing).
        var matches = assets.Where(asset => string.Equals(asset.Name, assetName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        var chosen = matches.Length == 1 ? matches[0] : null;
        if (chosen is null || !IsValidAssetName(chosen.Name))
        {
            return LlamaCppReleaseResult.NotFound();
        }

        var digest = NormalizeDigest(chosen.Digest);
        if (digest is null || chosen.Size is <= 0 or > LlamaCppArchiveDownloader.MaxDownloadBytes
                           || chosen.BrowserDownloadUrl != $"https://github.com/{Owner}/{Repo}/releases/download/{tag}/{chosen.Name}"
                           || !Uri.TryCreate(chosen.BrowserDownloadUrl, UriKind.Absolute, out var downloadUrl))
        {
            // No usable digest → not safely installable; fall through so the caller fails clearly rather than installing blind.
            return LlamaCppReleaseResult.NotFound();
        }

        return LlamaCppReleaseResult.ForAsset(release.TagName ?? tag, new LlamaCppReleaseAsset
        {
            Name = chosen.Name,
            DownloadUrl = downloadUrl,
            Digest = digest,
            Size = chosen.Size
        });
    }

    /// <summary>
    ///     Templates the expected asset name from the pin scheme for the live tag, then matches it against the live
    ///     <c>assets[]</c>.
    /// </summary>
    /// <remarks>
    ///     A direct name match wins; otherwise a token-based match on the os/variant/arch substrings takes over, so a
    ///     drifting CUDA version number does not break resolution. Returns the normalized asset, its digest stripped
    ///     of the <c>sha256:</c> prefix, or <see langword="null" /> when nothing usable matches.
    /// </remarks>
    private static LlamaCppReleaseAsset? MatchAsset(IReadOnlyList<GitHubAsset> assets, string tag, OSPlatform os, Architecture arch, GpuVariant variant)
    {
        // Never the CPU floor for a GPU request: an arm64 CUDA install would otherwise resolve the CPU archive and record it as CUDA.
        var pin = LlamaCppReleasePins.ResolveForAcquisition(os, arch, variant);
        if (pin is null)
        {
            return null;
        }

        // Re-template the pinned asset name onto the requested tag (pin tag substring → requested tag).
        var expectedName = pin.AssetName.Replace(LlamaCppReleasePins.PinnedTag, tag, StringComparison.Ordinal);

        var matches = assets.Where(asset => string.Equals(asset.Name, expectedName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length == 0)
        {
            matches = assets.Where(asset => IsValidAssetName(asset.Name) && MatchesByTokens(asset.Name, expectedName)).Take(2).ToArray();
        }

        var chosen = matches.Length == 1 ? matches[0] : null;
        if (chosen is null)
        {
            return null;
        }

        // The asset name is a live-API value that downstream interpolates into a temp path + download URL. Gate it on the
        // file-name alphabet (no path/URL separators, no "..") before returning so a hostile/garbled name never escapes.
        if (!IsValidAssetName(chosen.Name))
        {
            return null;
        }

        var digest = NormalizeDigest(chosen.Digest);
        if (digest is null || chosen.Size is <= 0 or > LlamaCppArchiveDownloader.MaxDownloadBytes
                           || chosen.BrowserDownloadUrl != $"https://github.com/{Owner}/{Repo}/releases/download/{tag}/{chosen.Name}"
                           || !Uri.TryCreate(chosen.BrowserDownloadUrl, UriKind.Absolute, out var downloadUrl))
        {
            // An asset whose digest field is absent/unparseable is not safely installable — fall through a tier.
            return null;
        }

        return new LlamaCppReleaseAsset
        {
            Name = chosen.Name,
            DownloadUrl = downloadUrl,
            Digest = digest,
            Size = chosen.Size
        };
    }

    /// <summary>
    ///     Token match tolerant of CUDA-version drift: the candidate must carry the same archive extension and every
    ///     distinguishing token of the expected name except a purely-numeric version token such as <c>12.4</c>.
    /// </summary>
    /// <remarks>
    ///     Only the main asset is matched here; the CUDA <c>cudart-…</c> companion is resolved separately
    ///     through <see cref="ResolveCompanionAssetAsync" />, and is refused here: the Linux one carries every token of its main asset.
    /// </remarks>
    private static bool MatchesByTokens(string candidate, string expectedName)
    {
        if (candidate.StartsWith("cudart-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var (expectedStem, expectedExt) = SplitArchive(expectedName);
        var (candidateStem, candidateExt) = SplitArchive(candidate);
        if (!string.Equals(expectedExt, candidateExt, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidateTokens = candidateStem.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in expectedStem.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (LooksLikeVersionToken(token))
            {
                continue;
            }

            if (!candidateTokens.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool LooksLikeVersionToken(string token)
    {
        return token.Length > 0 && token.All(static c => char.IsDigit(c) || c == '.');
    }

    private static ArchiveName SplitArchive(string name)
    {
        if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            return new ArchiveName(name[..^".tar.gz".Length], ".tar.gz");
        }

        var dot = name.LastIndexOf('.');
        return dot < 0 ? new ArchiveName(name, string.Empty) : new ArchiveName(name[..dot], name[dot..]);
    }

    /// <summary>
    ///     Strips a leading <c>sha256:</c> prefix; rejects anything that is not 64 hex chars. Case is preserved (the
    ///     downstream hash comparison is case-insensitive), avoiding a culture-dependent case fold.
    /// </summary>
    private static string? NormalizeDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        var value = digest.Trim();
        const string prefix = "sha256:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[prefix.Length..];
        }

        return value.Length == 64 && value.All(Uri.IsHexDigit) ? value : null;
    }

    private async Task<ReleaseLookup> GetReleaseByTagAsync(string tag, CancellationToken ct)
    {
        var requestUrl = $"{ApiBase}/repos/{Owner}/{Repo}/releases/tags/{tag}";
        return await GetReleaseAsync(requestUrl, ct).ConfigureAwait(false);
    }

    /// <summary>
    ///     Conditional GET against the Releases API with the ETag cache: the parsed release on success, or a
    ///     no-live-data signal — offline or rate-limited — the caller should propagate.
    /// </summary>
    /// <remarks>
    ///     A <c>304</c> reuses the cached parse; a <c>404</c> returns <c>(null, null)</c> so the caller treats it as
    ///     "not found" and falls through. On a rate-limited answer the reset hint (<c>Retry-After</c> or
    ///     <c>x-ratelimit-reset</c>) is recorded, so a caller can back off.
    /// </remarks>
    private async Task<ReleaseLookup> GetReleaseAsync(string requestUrl, CancellationToken ct)
    {
        if (RateLimitResetUtc > _timeProvider.GetUtcNow())
        {
            return new ReleaseLookup(null, LlamaCppReleaseResult.RateLimited());
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (_cache.TryGetValue(requestUrl, out var cached) && !string.IsNullOrEmpty(cached.ETag))
            {
                request.Headers.IfNoneMatch.ParseAdd(cached.ETag);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                return new ReleaseLookup(cached.Release, Signal: null);
            }

            if (IsRateLimited(response))
            {
                return new ReleaseLookup(Release: null, BackOff(response));
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ReleaseLookup(Release: null, Signal: null);
            }

            if (!response.IsSuccessStatusCode)
            {
                // Any other non-success (5xx etc.) is treated as transient no-live-data, never thrown to the caller.
                return new ReleaseLookup(Release: null, LlamaCppReleaseResult.Offline());
            }

            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, ct).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var release = JsonSerializer.Deserialize<GitHubRelease>(payload, JsonOptions);
            if (release is null)
            {
                return new ReleaseLookup(Release: null, LlamaCppReleaseResult.NotFound());
            }

            var etag = response.Headers.ETag?.ToString();
            _cache[requestUrl] = new CachedRelease
            {
                ETag = etag,
                Release = release,
                FetchedAtUtc = _timeProvider.GetUtcNow()
            };
            return new ReleaseLookup(release, Signal: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            return new ReleaseLookup(Release: null, LlamaCppReleaseResult.Offline());
        }
        catch (TaskCanceledException)
        {
            // Request timeout (not caller cancellation) — treat as offline, no live data.
            return new ReleaseLookup(Release: null, LlamaCppReleaseResult.Offline());
        }
        catch (JsonException)
        {
            return new ReleaseLookup(Release: null, LlamaCppReleaseResult.NotFound());
        }
    }

    private static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        // GitHub returns 403 with x-ratelimit-remaining: 0 on the unauthenticated limit.
        if (response.StatusCode == HttpStatusCode.Forbidden
            && response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining)
            && remaining.FirstOrDefault() == "0")
        {
            return true;
        }

        return false;
    }

    private static DateTimeOffset? ReadRateLimitReset(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return now + delta;
            }

            if (retryAfter.Date is { } date)
            {
                return date;
            }
        }

        if (response.Headers.TryGetValues("x-ratelimit-reset", out var resetValues)
            && long.TryParse(resetValues.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var epochSeconds) && epochSeconds is >= 0 and <= 253402300799)
        {
            return DateTimeOffset.FromUnixTimeSeconds(epochSeconds);
        }

        return null;
    }

    /// <summary>Validates a release tag against the upstream <c>b&lt;N&gt;</c> scheme before it is composed into any URL.</summary>
    public static bool IsValidTag(string? tag)
    {
        return !string.IsNullOrWhiteSpace(tag) && TagRegex().IsMatch(tag);
    }

    /// <summary>
    ///     Allow-list gate on a live-API asset name before it is returned for download: only the file-name alphabet, no
    ///     path/URL separators or <c>..</c> traversal segments.
    /// </summary>
    private static bool IsValidAssetName(string? assetName)
    {
        return !string.IsNullOrWhiteSpace(assetName)
               && !assetName.Contains("..", StringComparison.Ordinal)
               && AssetNameRegex().IsMatch(assetName);
    }

    [GeneratedRegex(@"\Av[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StableTagRegex();

    [GeneratedRegex(@"\Ab[0-9]{1,16}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AssetNameRegex();

    private sealed record CachedRelease
    {
        public required string? ETag { get; init; }

        public required GitHubRelease? Release { get; init; }

        public required DateTimeOffset FetchedAtUtc { get; init; }
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("assets")] IReadOnlyList<GitHubAsset>? Assets,
        bool Prerelease,
        bool Draft,
        string? Sha);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("size")] long Size);

    /// <summary>An archive file name split into its stem and its extension (<c>.tar.gz</c> counted as one extension).</summary>
    private sealed record ArchiveName(string Stem, string Ext);

    /// <summary>
    ///     The outcome of one Releases-API read: the parsed release, or a no-live-data signal the caller propagates.
    ///     Both <see langword="null" /> means "not found" (a 404), which the caller falls through on.
    /// </summary>
    private sealed record ReleaseLookup(GitHubRelease? Release, LlamaCppReleaseResult? Signal);
}
