namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The download client sends the stored token only to <c>https://huggingface.co</c> itself: a configured mirror,
///     plain http or another port never sees it, on the sha probe, the single stream, the range probe and every chunk.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class HfDownloadClientTokenTests : IDisposable
{
    private const string Token = "hf_sentinel_download_token";
    private static readonly byte[] Payload = Enumerable.Range(0, 16).Select(static value => (byte)value).ToArray();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-hf-token-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    [Arguments("https://hf-mirror.example", 1)]
    [Arguments("https://hf-mirror.example", 2)]
    [Arguments("http://huggingface.co", 1)]
    [Arguments("https://huggingface.co:8443", 2)]
    [Arguments("https://huggingface.co.example", 1)]
    public async Task ADownloadFromAnyOtherOrigin_NeverCarriesTheToken(string downloadBaseUrl, int connections)
    {
        var authorizations = await DownloadAsync(downloadBaseUrl, connections);

        AssertEx.True(authorizations.All(static authorization => authorization is null), "No request to another origin carried the stored token.");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ADownloadFromTheHub_StillCarriesTheTokenOnEveryRequest(int connections)
    {
        var authorizations = await DownloadAsync("https://huggingface.co", connections);

        AssertEx.True(authorizations.All(static authorization => authorization == $"Bearer {Token}"), "Every request to the Hub carries the token, as before.");
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task AGatedSmallFile_KeepsTheTokenOnTheHubsOwnRelativeRedirect_DropsItAtTheCdn_AndKeepsTheRange(int connections)
    {
        // The Hub answers a gated small file with a 307 to its own relative /api/resolve-cache/ path, which refuses a request
        // without the token and in turn redirects to a CDN that must never see it.
        using var rig = new RedirectRig(_root, connections, static request => request.RequestUri!.Host switch
        {
            "cdn-lfs.example" => Serve(request),
            _ when request.Headers.Authorization?.ToString() != $"Bearer {Token}" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            _ when request.RequestUri.AbsolutePath.StartsWith("/api/resolve-cache/", StringComparison.Ordinal) => Redirect(HttpStatusCode.Found,
                new Uri("https://cdn-lfs.example/blob?signature=1")),
            _ => Redirect(HttpStatusCode.TemporaryRedirect, new Uri("/api/resolve-cache/models/org/model/0123456789abcdef0123456789abcdef01234567/config.json", UriKind.Relative))
        });

        var result = await rig.Client.DownloadAsync("org/model", "config.json", "main", "org/model", Path.Combine(_root, "config.json"), Payload.Length, expectedSha256: null,
            progress: null, CancellationToken.None);

        AssertEx.Equal(Payload.Length, (int)result.SizeBytes);
        var landed = await File.ReadAllBytesAsync(Path.Combine(_root, "config.json"));
        AssertEx.True(Payload.SequenceEqual(landed), "The CDN's bytes landed.");
        var cdn = rig.Hops.Where(static hop => hop.Uri.Host == "cdn-lfs.example").ToList();
        var hub = rig.Hops.Where(static hop => hop.Uri.Host == "huggingface.co").ToList();
        AssertEx.True(cdn.Count >= connections, "Every byte request reached the CDN.");
        AssertEx.True(cdn.All(static hop => hop.Authorization is null), "The CDN never sees the token.");
        AssertEx.True(hub.All(static hop => hop.Authorization == $"Bearer {Token}"), "Both Hub hops carry the token.");
        AssertEx.True(hub.Any(static hop => hop.Uri.AbsolutePath.StartsWith("/api/resolve-cache/", StringComparison.Ordinal)), "The relative redirect was followed.");
        if (connections > 1)
        {
            AssertEx.True(cdn.All(static hop => hop.Range is not null), "Every ranged request keeps its Range across both hops.");
        }
    }

    [Test]
    public async Task ADownloadThatKeepsRedirecting_FailsAsANetworkFailure_AfterTheHopBound()
    {
        using var rig = new RedirectRig(_root, connections: 1, static request => Redirect(HttpStatusCode.TemporaryRedirect, new Uri(request.RequestUri!.AbsolutePath + "x", UriKind.Relative)));

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => rig.Client.DownloadAsync("org/model", "config.json", "main", "org/model",
            Path.Combine(_root, "config.json"), Payload.Length, expectedSha256: null, progress: null, CancellationToken.None));

        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason);
        AssertEx.Equal(HfRedirects.MaxRedirects + 1, rig.Hops.Count, "The first request and every allowed redirect were sent, and no more.");
    }

    [Test]
    public async Task ARedirectToPlainHttp_IsRefusedWithoutFollowingIt()
    {
        using var rig = new RedirectRig(_root, connections: 1, static request => request.RequestUri!.Host == "huggingface.co"
            ? Redirect(HttpStatusCode.Found, new Uri("http://cdn-lfs.example/blob"))
            : Serve(request));

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => rig.Client.DownloadAsync("org/model", "config.json", "main", "org/model",
            Path.Combine(_root, "config.json"), Payload.Length, expectedSha256: null, progress: null, CancellationToken.None));

        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason);
        AssertEx.True(rig.Hops.All(static hop => hop.Uri.Host == "huggingface.co"), "The plain-http target was never requested.");
    }

    // A Hub download client (token configured) whose byte requests, every hop of them, go through respond and are recorded.
    private sealed class RedirectRig : IDisposable
    {
        private readonly GgufStoreTestInfrastructure.ScriptedHandler _files;
        private readonly HttpClient _http;
        private readonly GgufStoreTestInfrastructure.ScriptedHandler _probes;
        private readonly HttpClient _resolveHttp;

        public RedirectRig(string root, int connections, Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _files = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
            {
                Hops.Enqueue(new Hop
                {
                    Uri = request.RequestUri!,
                    Authorization = request.Headers.Authorization?.ToString(),
                    Range = request.Headers.Range?.ToString()
                });
                return respond(request);
            });
            _probes = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage(HttpStatusCode.OK));
            _http = new HttpClient(_files, disposeHandler: false);
            _resolveHttp = new HttpClient(_probes, disposeHandler: false);
            var options = GgufStoreTestInfrastructure.Options(root);
            options.DownloadBaseUrl = "https://huggingface.co";
            options.ParallelDownloadMinimumBytes = 1;
            options.DownloadConnections = connections;
            // One attempt: a retry would repeat every hop and wait out its backoff.
            options.MaxDownloadRetries = 0;
            Client = GgufStoreTestInfrastructure.DownloadClient(_http, _resolveHttp, GgufStoreTestInfrastructure.TokenStore(Token), GgufStoreTestInfrastructure.AbundantSpace(),
                options);
        }

        public ConcurrentQueue<Hop> Hops { get; } = new();

        public HfDownloadClient Client { get; }

        public void Dispose()
        {
            _http.Dispose();
            _resolveHttp.Dispose();
            _files.Dispose();
            _probes.Dispose();
        }
    }

    private sealed record Hop
    {
        public required Uri Uri { get; init; }

        public required string? Authorization { get; init; }

        public required string? Range { get; init; }
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, Uri location) =>
        new(status)
        {
            Headers =
            {
                Location = location
            }
        };

    // The Authorization header of every request the download made (sha probe and byte requests), null where absent.
    private async Task<IReadOnlyCollection<string?>> DownloadAsync(string downloadBaseUrl, int connections)
    {
        var bytes = new ConcurrentQueue<string?>();
        var probes = new ConcurrentQueue<string?>();
        using var filesHandler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            bytes.Enqueue(request.Headers.Authorization?.ToString());
            return Serve(request);
        });
        using var probesHandler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            probes.Enqueue(request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.DownloadBaseUrl = downloadBaseUrl;
        options.ParallelDownloadMinimumBytes = 1;
        options.DownloadConnections = connections;
        using var http = new HttpClient(filesHandler, disposeHandler: false);
        using var resolveHttp = new HttpClient(probesHandler, disposeHandler: false);
        var client = GgufStoreTestInfrastructure.DownloadClient(http, resolveHttp, GgufStoreTestInfrastructure.TokenStore(Token), GgufStoreTestInfrastructure.AbundantSpace(), options);

        var result = await client.DownloadAsync("org/model", "config.json", "main", "org/model", Path.Combine(_root, "config.json"), Payload.Length, expectedSha256: null,
            progress: null, CancellationToken.None);

        AssertEx.Equal(Payload.Length, (int)result.SizeBytes);
        AssertEx.Equal(1, probes.Count, "The sha probe ran once.");
        AssertEx.True(bytes.Count >= connections, "Every byte request was recorded.");
        return [.. probes, .. bytes];
    }

    // The whole file, or exactly the asked-for range with a matching Content-Range, as a ranged origin answers.
    private static HttpResponseMessage Serve(HttpRequestMessage request)
    {
        if (request.Headers.Range?.Ranges.Single() is not { From: { } from, To: { } to })
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Payload)
            };
        }

        var content = new ByteArrayContent(Payload[(int)from..((int)to + 1)]);
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Payload.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = content
        };
    }
}
