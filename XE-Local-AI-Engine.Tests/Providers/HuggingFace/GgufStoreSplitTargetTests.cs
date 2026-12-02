namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using Infra = GgufStoreTestInfrastructure;

/// <summary>
///     A quant published only as a split GGUF is refused before any byte is transferred: an install fetches one file, and
///     the first split alone is not the model. The tests drive the real discovery over a scripted Hub.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class GgufStoreSplitTargetTests
{
    private const string FirstSplit = "Demo-Model-Q4_K_M-00001-of-00002.gguf";
    private const string SecondSplit = "Demo-Model-Q4_K_M-00002-of-00002.gguf";
    private static readonly string Commit = new('c', count: 40);
    private static readonly byte[] Split = Encoding.ASCII.GetBytes("split-bytes");

    [Test]
    public async Task TheStore_RefusesASplitOnlyQuant_BeforeAnyDownload()
    {
        using var hub = new SplitHub();

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, progress: null, CancellationToken.None));

        AssertSplitRefusal(failure, hub);
    }

    [Test]
    public async Task TheDownloadTransaction_RefusesASplitOnlyQuant_BeforeAnyDownload()
    {
        using var hub = new SplitHub();

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => hub.Transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None));

        AssertSplitRefusal(failure, hub);
    }

    private static void AssertSplitRefusal(HuggingFaceDownloadException failure, SplitHub hub)
    {
        AssertEx.Equal(HuggingFaceDownloadFailure.NotFound, failure.Reason, "The refusal is final, never retried as transient.");
        AssertEx.Contains(failure.Message, "split GGUF");
        AssertEx.False(hub.RequestedUris.Any(static uri => uri.Contains("/resolve/", StringComparison.Ordinal)), "No byte of any split was requested.");
    }

    /// <summary>A scripted Hub whose repo lists one quant as two splits and no merged file.</summary>
    private sealed class SplitHub : IDisposable
    {
        private readonly TempDirectory _models = new("xe-hf-test");
        private readonly HttpClient _hubHttp;
        private readonly HttpClient _downloadHttp;
        private readonly GgufStoreTestInfrastructure.ScriptedHandler _handler;
        private readonly GgufModelRegistry _registry;
        private readonly List<string> _requestedUris = [];

        public SplitHub()
        {
            var listing = $$"""
                            { "id": "{{Infra.RepoId}}", "sha": "{{Commit}}", "gated": false, "siblings": [ {{Sibling(FirstSplit)}}, {{Sibling(SecondSplit)}} ] }
                            """;
            _handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
            {
                var uri = request.RequestUri!.AbsoluteUri;
                _requestedUris.Add(uri);
                if (uri.Contains("/api/models/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(listing, Encoding.UTF8, "application/json")
                    };
                }

                var bytes = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Split)
                };
                bytes.Headers.TryAddWithoutValidation("X-Repo-Commit", Commit);
                return bytes;
            });
            _hubHttp = new HttpClient(_handler, disposeHandler: false);
            _downloadHttp = new HttpClient(_handler, disposeHandler: false);

            var options = Infra.Options(_models.Path);
            options.MaxDownloadRetries = 0;
            _registry = Infra.Registry(options);
            var hubClient = new HfHubClient(_hubHttp, options, NullLogger<HfHubClient>.Instance, TimeProvider.System);
            var discovery = new HuggingFaceGgufDiscovery(hubClient, Infra.HeaderReader(options), options, NullLogger<HuggingFaceGgufDiscovery>.Instance);
            var download = Infra.DownloadClient(_downloadHttp, Infra.NoTokenStore(), Infra.AbundantSpace(), options);
            Store = Infra.Store(download, discovery, _registry, options);
            Transaction = new HuggingFaceGgufDownloadTransaction(download, discovery, _registry, options, TimeProvider.System);
        }

        public HuggingFaceGgufStore Store { get; }

        public HuggingFaceGgufDownloadTransaction Transaction { get; }

        public IReadOnlyList<string> RequestedUris => _requestedUris;

        public void Dispose()
        {
            _registry.Dispose();
            _hubHttp.Dispose();
            _downloadHttp.Dispose();
            _handler.Dispose();
            _models.Dispose();
        }

        private static string Sibling(string fileName) =>
            $$"""{ "rfilename": "{{fileName}}", "size": {{Split.Length}}, "lfs": { "sha256": "{{SafetensorsHubFake.Sha256(Split)}}", "size": {{Split.Length}} } }""";
    }
}
