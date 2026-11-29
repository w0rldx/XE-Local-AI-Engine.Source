namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     A scripted Hugging Face Hub for the safetensors discovery and the custom-model inspector: one repo's detail at a
///     commit, its files' bytes behind <c>resolve/</c>, and a log of every request with its <c>Authorization</c> header.
/// </summary>
/// <remarks>
///     Every value is made up. A weight file is listed with a declared size and an LFS SHA-256 but is never served: a
///     request for one is recorded and answered 500, so a test can prove no inspect fetched weight bytes.
/// </remarks>
internal sealed class SafetensorsHubFake : HttpMessageHandler
{
    public const string Sha = "0123456789abcdef0123456789abcdef01234567";
    public const string Origin = "https://huggingface.co";
    public const string SentinelToken = "hf_sentinel_token_value";

    private readonly List<Recorded> _requests = [];

    public string RepoId { get; set; } = "Qwen/Qwen3-4B-AWQ";

    /// <summary>The <c>id</c> the detail answers with; <see langword="null" /> leaves the member out.</summary>
    public string? CanonicalId { get; set; } = "Qwen/Qwen3-4B-AWQ";

    /// <summary>The <c>private</c> flag; <see langword="null" /> leaves the member out.</summary>
    public bool? IsPrivate { get; set; } = false;

    public bool IsGated { get; set; }

    public string? License { get; set; } = "apache-2.0";

    /// <summary>The commit the default branch points at; the detail answers with it.</summary>
    public string DefaultSha { get; set; } = Sha;

    /// <summary>The bytes served for each root file the repo lists.</summary>
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>Listed weight files and their declared sizes; never served.</summary>
    public Dictionary<string, long> Weights { get; } = new(StringComparer.Ordinal);

    /// <summary>Declared sizes that override the served length.</summary>
    public Dictionary<string, long> DeclaredSizes { get; } = new(StringComparer.Ordinal);

    /// <summary>LFS SHA-256 values published for non-weight files (git files publish none).</summary>
    public Dictionary<string, string> PublishedSha { get; } = new(StringComparer.Ordinal);

    /// <summary>Extra sibling names listed with size 1 and no content (README, code, pickles).</summary>
    public List<string> ExtraSiblings { get; } = [];

    /// <summary>The repo's <c>tags</c> (for example <c>license:mit</c>); left out when empty.</summary>
    public List<string> Tags { get; } = [];

    /// <summary>The detail's <c>downloads</c> count; <see langword="null" /> leaves the member out.</summary>
    public long? Downloads { get; set; }

    /// <summary>Answers a request before the default routing when it returns non-null.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public IReadOnlyList<Recorded> Requests => _requests;

    public int WeightRequests => _requests.Count(static request => request.Uri.AbsolutePath.EndsWith(".safetensors", StringComparison.Ordinal));

    public static string Sha256(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

#pragma warning disable CA2000 // Each client is owned by the object built over it; none holds sockets, and the test's using disposes the fake.

    /// <summary>A Hub client over this fake with the metadata cache on, as in production.</summary>
    public HfHubClient HubClient(HuggingFaceOptions? options = null, TimeProvider? time = null) =>
        new(Http(), options ?? Options(), NullLogger<HfHubClient>.Instance, time ?? TimeProvider.System);

    public HuggingFaceSafetensorsDiscovery Discovery(IHfTokenStore? tokens = null, HuggingFaceOptions? options = null, TimeProvider? time = null)
    {
        options ??= Options();
        time ??= TimeProvider.System;
        return new HuggingFaceSafetensorsDiscovery(HubClient(options, time), Http(), tokens ?? Tokens(token: null), options, time);
    }

    public HuggingFaceBaseCheckpointStore CheckpointStore(HuggingFaceOptions? options = null)
    {
        options ??= Options();
        var downloads = GgufStoreTestInfrastructure.DownloadClient(Http(), Tokens(token: null), GgufStoreTestInfrastructure.AbundantSpace(), options);
        return new HuggingFaceBaseCheckpointStore(HubClient(options), downloads, NullLogger<HuggingFaceBaseCheckpointStore>.Instance);
    }
#pragma warning restore CA2000

    public static HuggingFaceOptions Options(string downloadBaseUrl = Origin) =>
        new()
        {
            HubBaseUrl = Origin,
            DownloadBaseUrl = downloadBaseUrl,
            ModelsDirectory = Path.GetTempPath()
        };

    public static IHfTokenStore Tokens(string? token)
    {
        var tokens = Substitute.For<IHfTokenStore>();
        tokens.GetTokenAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(token));
        tokens.HasTokenAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(token is not null));
        return tokens;
    }

    public string DetailJson()
    {
        var siblings = new List<Dictionary<string, object>>();
        foreach (var (name, bytes) in Files)
        {
            var sibling = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["rfilename"] = name,
                ["size"] = DeclaredSizes.GetValueOrDefault(name, bytes.Length)
            };
            if (PublishedSha.TryGetValue(name, out var sha))
            {
                sibling["lfs"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["sha256"] = sha,
                    ["size"] = sibling["size"]
                };
            }

            siblings.Add(sibling);
        }

        foreach (var (name, size) in Weights)
        {
            siblings.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["rfilename"] = name,
                ["size"] = size,
                ["lfs"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["sha256"] = Sha256(Encoding.UTF8.GetBytes(name)),
                    ["size"] = size
                }
            });
        }

        siblings.AddRange(ExtraSiblings.Select(static name => new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["rfilename"] = name,
            ["size"] = 1
        }));
        var detail = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sha"] = DefaultSha,
            ["cardData"] = License is null
                ? null
                : new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["license"] = License
                },
            ["siblings"] = siblings
        };
        if (CanonicalId is not null)
        {
            detail["id"] = CanonicalId;
        }

        // The Hub's gated union: absent (or false) for an open repo, "manual" or "auto" for a gated one.
        if (IsGated)
        {
            detail["gated"] = "manual";
        }

        if (IsPrivate is { } isPrivate)
        {
            detail["private"] = isPrivate;
        }

        if (Tags.Count > 0)
        {
            detail["tags"] = Tags;
        }

        if (Downloads is { } downloads)
        {
            detail["downloads"] = downloads;
        }

        return JsonSerializer.Serialize(detail);
    }

    /// <summary>A body with no <c>Content-Length</c>, as a chunked response arrives.</summary>
    public static HttpContent Unsized(byte[] bytes) =>
        new StreamContent(new UnseekableStream(bytes));

    /// <summary>
    ///     A body with no <c>Content-Length</c> that hands out at most <paramref name="chunkBytes" /> per read, running
    ///     <paramref name="beforeRead" /> first (a test moves its clock there, as a server that trickles the body).
    /// </summary>
    public static HttpContent Chunked(byte[] bytes, int chunkBytes, Action? beforeRead = null) =>
        new StreamContent(new ChunkedStream(bytes, chunkBytes, beforeRead));

    /// <summary>
    ///     A body that serves <paramref name="bytes" />, then completes <paramref name="stalled" /> and parks the next read until it is
    ///     cancelled, as a server that stalls (or a process that stops) before the end of the body.
    /// </summary>
    public static HttpContent StallingAfter(byte[] bytes, TaskCompletionSource stalled) =>
        new StreamContent(new StallingAfterStream(bytes, stalled));

    /// <summary>A body whose first read never completes until it is cancelled, as a server that stalls after the headers.</summary>
    public static HttpContent Stalled() =>
        new StreamContent(new StalledStream());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _requests.Add(new Recorded
        {
            Uri = request.RequestUri!,
            Authorization = request.Headers.Authorization?.ToString()
        });
#pragma warning disable CA2000 // The response is handed to the HttpClient, which owns and disposes it.
        return Task.FromResult(Override?.Invoke(request) ?? Route(request.RequestUri!));
#pragma warning restore CA2000
    }

    // A client per caller over this one fake; it never disposes the handler, which the test's using owns.
#pragma warning disable CA2000 // In-memory client with no sockets; the fake (its handler) is disposed by the test.
    private HttpClient Http() =>
        new(this, disposeHandler: false);
#pragma warning restore CA2000

    private HttpResponseMessage Route(Uri uri)
    {
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (path.StartsWith("/api/models/", StringComparison.Ordinal))
        {
            return Json(DetailJson());
        }

        if (path.StartsWith("/api/models", StringComparison.Ordinal))
        {
            return Json("[]");
        }

        var prefix = $"/{RepoId}/resolve/{Sha}/";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Files.TryGetValue(path[prefix.Length..], out var bytes))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
        }

        return new HttpResponseMessage(path.EndsWith(".safetensors", StringComparison.Ordinal) ? HttpStatusCode.InternalServerError : HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    // A stream whose length StreamContent cannot compute, so no Content-Length header is set.
    private sealed class UnseekableStream : MemoryStream
    {
        public UnseekableStream(byte[] bytes)
            : base(bytes)
        {
        }

        public override bool CanSeek => false;
    }

    private sealed class ChunkedStream : MemoryStream
    {
        private readonly Action? _beforeRead;
        private readonly int _chunkBytes;

        public ChunkedStream(byte[] bytes, int chunkBytes, Action? beforeRead)
            : base(bytes)
        {
            _chunkBytes = chunkBytes;
            _beforeRead = beforeRead;
        }

        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _beforeRead?.Invoke();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, _chunkBytes)], cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // Waits for cancellation, never for time.
    private sealed class StalledStream : MemoryStream
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // Signals once its bytes are out, then waits for cancellation, never for time.
    private sealed class StallingAfterStream : MemoryStream
    {
        private readonly TaskCompletionSource _stalled;

        public StallingAfterStream(byte[] bytes, TaskCompletionSource stalled)
            : base(bytes)
        {
            _stalled = stalled;
        }

        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                return read;
            }

            _stalled.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    /// <summary>One request the fake saw.</summary>
    public sealed class Recorded
    {
        public required Uri Uri { get; init; }

        public required string? Authorization { get; init; }
    }
}
