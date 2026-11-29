namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Net;
using System.Security.Cryptography;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     <see cref="ISafetensorsRepoDiscovery" /> over <see cref="HfHubClient" /> for metadata and a no-redirect client for
///     file reads, so every redirect is followed by <see cref="HfRedirects" />: only to https, carrying the token only
///     while its own target is still the Hub.
/// </summary>
internal sealed class HuggingFaceSafetensorsDiscovery : ISafetensorsRepoDiscovery
{
    private const int MaxSearchResults = 30;
    private const int CopyBufferSize = 81920;

    /// <summary>The longest one file body may take to arrive in total, however steadily it trickles; the read-idle bound comes on top.</summary>
    internal static readonly TimeSpan MaxFileReadTime = TimeSpan.FromMinutes(2);

    private readonly HfHubClient _hubClient;
    private readonly HttpClient _noRedirectClient;
    private readonly HuggingFaceOptions _options;
    private readonly IHfTokenStore _tokenStore;
    private readonly TimeProvider _time;

    /// <param name="noRedirectClient">A client that does not follow redirects itself (the resolve probe's).</param>
    public HuggingFaceSafetensorsDiscovery(HfHubClient hubClient, HttpClient noRedirectClient, IHfTokenStore tokenStore, HuggingFaceOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(hubClient);
        ArgumentNullException.ThrowIfNull(noRedirectClient);
        ArgumentNullException.ThrowIfNull(tokenStore);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _hubClient = hubClient;
        _noRedirectClient = noRedirectClient;
        _tokenStore = tokenStore;
        _options = options;
        _time = time;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SafetensorsRepoSummary>> SearchAsync(SafetensorsSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var listQuery = new HubListQuery
        {
            Filter = "safetensors",
            PipelineTag = "text-generation",
            Sort = query.Sort switch
            {
                SafetensorsSearchSort.Downloads => "downloads",
                SafetensorsSearchSort.Likes => "likes",
                SafetensorsSearchSort.LastModified => "lastModified",
                _ => "trendingScore"
            },
            Limit = Math.Clamp(query.Limit, min: 1, MaxSearchResults),
            SearchText = query.SearchText
        };
        var models = await _hubClient.ListModelsAsync(listQuery, ct).ConfigureAwait(false);

        // A repo may carry no pipeline_tag at all, and the listing matches text as a ranked substring, so text naming one repo exactly can miss it. That
        // repo is read directly (inspect refuses it if it is no text model); it joins the results only when public with root safetensors weights.
        var searchText = query.SearchText?.Trim();
        if (HuggingFaceRepoId.IsValid(searchText)
            && !models.Any(model => string.Equals(model.RepoId, searchText, StringComparison.OrdinalIgnoreCase))
            && await ReadExactRepoOrNullAsync(searchText, ct).ConfigureAwait(false) is { } exact)
        {
            models = [exact, .. models.Take(listQuery.Limit - 1)];
        }

        return models.Select(static model => new SafetensorsRepoSummary
                     {
                         RepoId = model.RepoId,
                         IsGated = model.IsGated,
                         Downloads = model.Downloads,
                         Likes = model.Likes,
                         LastModified = model.LastModified,
                         License = model.License,
                         IsTrustedPublisher = GgufPublisherTrust.IsTrustedPublisher(model.RepoId)
                     })
                     .ToList();
    }

    // The repo the text names, read at its default branch: a search hit only when it is public and keeps safetensors weights at its root.
    private async Task<HubModelSummary?> ReadExactRepoOrNullAsync(string repoId, CancellationToken ct)
    {
        var detail = await _hubClient.GetRepoAsync(repoId, ct).ConfigureAwait(false);
        return detail is { IsPrivate: false }
               && detail.Files.Any(static file => !file.FileName.Contains('/', StringComparison.Ordinal)
                                                  && file.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase))
            ? new HubModelSummary
            {
                RepoId = detail.RepoId,
                IsGated = detail.IsGated,
                Downloads = detail.Downloads,
                Likes = detail.Likes,
                LastModified = detail.LastModified,
                License = detail.License ?? detail.LicenseTag,
                FileNames = [.. detail.Files.Select(static file => file.FileName)]
            }
            : null;
    }

    /// <inheritdoc />
    public async Task<string?> ResolveDefaultBranchAsync(string repoId, CancellationToken ct)
    {
        var detail = await _hubClient.GetRepoUncachedAsync(repoId, ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(detail?.Revision) ? null : detail.Revision;
    }

    /// <inheritdoc />
    public async Task<SafetensorsRepoDetail?> GetRepoAtAsync(string repoId, string revision, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        var detail = await _hubClient.GetRepoAsync(repoId, revision, ct).ConfigureAwait(false);
        return detail is null
            ? null
            : new SafetensorsRepoDetail
            {
                CanonicalId = detail.CanonicalId,
                IsPrivate = detail.IsPrivate,
                IsGated = detail.IsGated,
                License = detail.License ?? detail.LicenseTag,
                Revision = detail.Revision,
                Files = detail.Files.Select(static file => new SafetensorsRepoFile
                              {
                                  FileName = file.FileName,
                                  SizeBytes = file.SizeBytes,
                                  Sha256 = file.Sha256
                              })
                              .ToList()
            };
    }

    /// <inheritdoc />
    public async Task<SafetensorsFileContent> ReadFileAsync(SafetensorsFileRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!HuggingFaceRepoId.IsValid(request.RepoId) || request.FileName.Contains('/', StringComparison.Ordinal)
                                                       || !GgufFilePath.IsSafeRelativePath(request.FileName) || request.Revision.Length != 40
                                                       || !request.Revision.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("The read must name a valid repo, a 40-hex commit and a root file.", nameof(request));
        }

        if (request.DeclaredSizeBytes <= 0 || request.DeclaredSizeBytes > request.CapBytes)
        {
            throw new SafetensorsReadException(SafetensorsReadFailure.TooLarge, "The file is larger than the engine reads for an inspection, or its size is unknown.");
        }

        var token = request.Gated ? await GatedTokenOrNullAsync(ct).ConfigureAwait(false) : null;
        using var message = new HttpRequestMessage(HttpMethod.Get,
            $"{_options.DownloadBaseUrl.TrimEnd('/')}/{HuggingFaceRepoId.EscapePath(request.RepoId)}/resolve/{request.Revision}/{Uri.EscapeDataString(request.FileName)}");
        using var response = await SendAsync(message, token, ct).ConfigureAwait(false);
        EnsureSuccess(response.StatusCode);
        if (response.Content.Headers.ContentLength > request.DeclaredSizeBytes)
        {
            throw Overrun();
        }

        var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
        {
            return await ReadExactlyAsync(body, request, TimeSpan.FromSeconds(_options.DownloadReadIdleTimeoutSeconds), _time, ct).ConfigureAwait(false);
        }
    }

    // The stored token for a gated read, refused before any request unless the origin is https://huggingface.co itself.
    private async Task<string?> GatedTokenOrNullAsync(CancellationToken ct)
    {
        var token = await _tokenStore.GetTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return Uri.TryCreate(_options.DownloadBaseUrl, UriKind.Absolute, out var origin) && HfTokenOrigin.MayCarryToken(origin)
            ? token
            : throw new SafetensorsReadException(SafetensorsReadFailure.UntrustedOrigin, "The token is only sent to https://huggingface.co.");
    }

    // Every redirect is followed by HfRedirects: the Hub's same-origin resolve-cache hop keeps the token, a CDN or any other host never sees it.
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, string? token, CancellationToken ct)
    {
        try
        {
            return await HfRedirects.SendAsync(_noRedirectClient, message, token, static reason => new SafetensorsReadException(SafetensorsReadFailure.Unavailable, reason), ct)
                                    .ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new SafetensorsReadException(SafetensorsReadFailure.Unavailable, "Hugging Face could not be reached.", exception);
        }
        catch (TaskCanceledException exception) when (!ct.IsCancellationRequested)
        {
            throw new SafetensorsReadException(SafetensorsReadFailure.Unavailable, "The file read from Hugging Face timed out.", exception);
        }
    }

    // Reads at most declared + 1 bytes, so an overrun is seen without streaming the rest of a hostile body. The headers are
    // bounded by the client's timeout, the body by the read-idle bound (none when it is <= 0) and by MaxFileReadTime overall.
    private static async Task<SafetensorsFileContent> ReadExactlyAsync(Stream body, SafetensorsFileRequest request, TimeSpan readIdleTimeout, TimeProvider time, CancellationToken ct)
    {
        var declared = request.DeclaredSizeBytes;
        var kept = request.KeepBytes ? new byte[declared] : null;
        var buffer = new byte[CopyBufferSize];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long total = 0;
        var started = time.GetTimestamp();
        try
        {
            while (true)
            {
                // One source carries both bounds: each read gets the read-idle window or the time left overall, whichever is shorter.
                var left = MaxFileReadTime - time.GetElapsedTime(started);
                if (left <= TimeSpan.Zero)
                {
                    await bound.CancelAsync().ConfigureAwait(false);
                }
                else
                {
                    bound.CancelAfter(readIdleTimeout > TimeSpan.Zero && readIdleTimeout < left ? readIdleTimeout : left);
                }

                bound.Token.ThrowIfCancellationRequested();
                var read = await body.ReadAsync(buffer.AsMemory(start: 0, (int)Math.Min(buffer.Length, declared + 1 - total)), bound.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (total + read > declared)
                {
                    throw Overrun();
                }

                if (kept is not null)
                {
                    buffer.AsSpan(start: 0, read).CopyTo(kept.AsSpan((int)total));
                }

                hash.AppendData(buffer, offset: 0, read);
                total += read;
            }
        }
        catch (IOException exception)
        {
            throw new SafetensorsReadException(SafetensorsReadFailure.Unavailable, "The connection dropped while the file was read.", exception);
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            throw new SafetensorsReadException(SafetensorsReadFailure.Unavailable, "The file read from Hugging Face stalled or took too long to arrive.", exception);
        }

        return total == declared
            ? new SafetensorsFileContent
            {
                Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset()),
                Bytes = kept ?? ReadOnlyMemory<byte>.Empty
            }
            : throw new SafetensorsReadException(SafetensorsReadFailure.ShortBody, "The file ended before the size the repo declares.");
    }

    private static void EnsureSuccess(HttpStatusCode status)
    {
        switch (status)
        {
            case HttpStatusCode.OK:
                return;
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new SafetensorsReadException(SafetensorsReadFailure.Unauthorized, "Hugging Face refused access to the file.");
            case HttpStatusCode.NotFound:
                throw new SafetensorsReadException(SafetensorsReadFailure.NotFound, "The file was not found at the pinned commit.");
            default:
                throw new SafetensorsReadException(SafetensorsReadFailure.Unavailable, $"Hugging Face answered the file read with HTTP status {(int)status}.");
        }
    }

    private static SafetensorsReadException Overrun() =>
        new(SafetensorsReadFailure.Overrun, "The server sent more than the size the repo declares.");
}
