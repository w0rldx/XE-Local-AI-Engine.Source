namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using Infra = GgufStoreTestInfrastructure;

/// <summary>
///     A GGUF pull pinned to a commit takes the weight and projector sizes and digests from that commit, not from the
///     default branch, where the same file name can differ in size. A branch pull is pinned to the commit its listing resolved.
/// </summary>
/// <remarks>The download client holds every file to its exact declared size. These tests drive the real discovery over a scripted Hub.</remarks>
[Category(TestCategories.Unit)]
public sealed class GgufStorePinnedRevisionTests
{
    private const string ProjectorFile = "mmproj-F16.gguf";
    private static readonly string Head = new('b', count: 40);
    private static readonly string Pin = new('a', count: 40);

    private static readonly byte[] PinnedWeight = Encoding.ASCII.GetBytes("pinned-weight");
    private static readonly byte[] HeadWeight = Encoding.ASCII.GetBytes("a-longer-weight-at-head");
    private static readonly byte[] PinnedProjector = Encoding.ASCII.GetBytes("pinned-mmproj");
    private static readonly byte[] HeadProjector = Encoding.ASCII.GetBytes("a-longer-projector-at-head");

    [Test]
    public async Task APinnedPull_WhoseWeightDiffersInSizeAtTheHead_DownloadsThePinnedBytes()
    {
        using var hub = new PinnedHub(headWeight: HeadWeight, headProjector: null, withProjector: false);

        var handle = await hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Revision = Pin
        }, progress: null, CancellationToken.None);

        AssertEx.Equal(PinnedWeight.Length, handle.SizeBytes, "The weight is held to the size it has at the pinned commit.");
        AssertEx.True((await File.ReadAllBytesAsync(handle.LocalPath)).SequenceEqual(PinnedWeight));
    }

    [Test]
    public async Task APinnedPull_WhoseProjectorDiffersInSizeAtTheHead_KeepsThePinnedProjector()
    {
        // Same weight at both commits, so only the projector's head metadata could go wrong.
        using var hub = new PinnedHub(headWeight: PinnedWeight, headProjector: HeadProjector, withProjector: true);

        var handle = await hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Revision = Pin
        }, progress: null, CancellationToken.None);

        var projectorPath = await hub.Store.ResolveProjectorFilePathAsync(handle.ModelName, CancellationToken.None);
        AssertEx.NotNull(projectorPath, "The pinned projector is installed, not silently dropped to text-only.");
        AssertEx.True((await File.ReadAllBytesAsync(projectorPath!)).SequenceEqual(PinnedProjector));
    }

    [Test]
    public async Task ABranchPull_WhoseBranchAdvancesAfterTheWeights_FetchesTheProjectorAtTheOriginalCommit()
    {
        var advanced = false;
        var pinnedJson = PinnedHub.Listing(Pin, PinnedWeight, PinnedProjector);
        var headJson = PinnedHub.Listing(Head, PinnedWeight, HeadProjector);
        using var hub = new PinnedHub(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            var atBranch = url.Contains("/main", StringComparison.Ordinal);
            if (url.Contains("/api/models/", StringComparison.Ordinal))
            {
                return PinnedHub.Json(atBranch && advanced ? headJson : pinnedJson);
            }

            if (!url.EndsWith(ProjectorFile, StringComparison.Ordinal))
            {
                // The branch moves to a commit with another projector once the weights have been served.
                advanced = true;
                return PinnedHub.Bytes(PinnedWeight, Pin);
            }

            return atBranch && advanced ? PinnedHub.Bytes(HeadProjector, Head) : PinnedHub.Bytes(PinnedProjector, Pin);
        });

        var handle = await hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Revision = "main"
        }, progress: null, CancellationToken.None);

        var projectorPath = await hub.Store.ResolveProjectorFilePathAsync(handle.ModelName, CancellationToken.None);
        AssertEx.NotNull(projectorPath, "The projector is installed.");
        AssertEx.True((await File.ReadAllBytesAsync(projectorPath!)).SequenceEqual(PinnedProjector), "The projector comes from the commit the weights were listed at.");
    }

    [Test]
    public async Task AnInstallAtOneCommit_IsNotReturnedForAPullPinnedToAnother_AndIsReusedAtItsOwn()
    {
        var fetched = new List<string>();
        using var hub = new PinnedHub(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            var atHead = url.Contains(Head, StringComparison.Ordinal);
            if (url.Contains("/api/models/", StringComparison.Ordinal))
            {
                return PinnedHub.Json(atHead ? PinnedHub.Listing(Head, HeadWeight, projector: null) : PinnedHub.Listing(Pin, PinnedWeight, projector: null));
            }

            fetched.Add(url);
            return atHead ? PinnedHub.Bytes(HeadWeight, Head) : PinnedHub.Bytes(PinnedWeight, Pin);
        });
        var installed = await hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Revision = Pin
        }, progress: null, CancellationToken.None);
        var fetchedForInstall = fetched.Count;

        var conflict = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Revision = Head
        }, progress: null, CancellationToken.None));

        AssertEx.Equal(HuggingFaceDownloadFailure.DestinationConflict, conflict.Reason);
        AssertEx.Equal(fetchedForInstall, fetched.Count, "Nothing is downloaded over the installed file.");
        AssertEx.True((await File.ReadAllBytesAsync(installed.LocalPath)).SequenceEqual(PinnedWeight), "The installed weights are untouched.");
        AssertEx.Equal(Pin, (await hub.Registry.FindAsync(installed.ModelName, CancellationToken.None))?.SourceRevision);

        var reused = await hub.Store.EnsureModelAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Revision = Pin
        }, progress: null, CancellationToken.None);

        AssertEx.Equal(installed.LocalPath, reused.LocalPath);
        AssertEx.Equal(fetchedForInstall, fetched.Count, "A pull at the installed commit reuses the file.");
    }

    /// <summary>A scripted Hub whose default branch and pinned commit list the same file names at different sizes.</summary>
    private sealed class PinnedHub : IDisposable
    {
        private readonly TempDirectory _models = new("xe-hf-test");
        private readonly HttpClient _hubHttp;
        private readonly HttpClient _downloadHttp;
        private readonly GgufStoreTestInfrastructure.ScriptedHandler _handler;
        private readonly GgufModelRegistry _registry;

        public PinnedHub(byte[] headWeight, byte[]? headProjector, bool withProjector)
            : this(PinnedOnly(Listing(Head, headWeight, withProjector ? headProjector : null), Listing(Pin, PinnedWeight, withProjector ? PinnedProjector : null)))
        {
        }

        public PinnedHub(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => respond(request));
            _hubHttp = new HttpClient(_handler, disposeHandler: false);
            _downloadHttp = new HttpClient(_handler, disposeHandler: false);

            var options = Infra.Options(_models.Path);
            // A size mismatch is retried as transient; fail on the first attempt instead of backing off.
            options.MaxDownloadRetries = 0;
            _registry = Infra.Registry(options);
            var hubClient = new HfHubClient(_hubHttp, options, NullLogger<HfHubClient>.Instance, TimeProvider.System);
            var discovery = new HuggingFaceGgufDiscovery(hubClient, Infra.HeaderReader(options), options, NullLogger<HuggingFaceGgufDiscovery>.Instance);
            var download = Infra.DownloadClient(_downloadHttp, Infra.NoTokenStore(), Infra.AbundantSpace(), options);
            Store = Infra.Store(download, discovery, _registry, options);
        }

        public HuggingFaceGgufStore Store { get; }

        public GgufModelRegistry Registry => _registry;

        public void Dispose()
        {
            _registry.Dispose();
            _hubHttp.Dispose();
            _downloadHttp.Dispose();
            _handler.Dispose();
            _models.Dispose();
        }

        public static HttpResponseMessage Bytes(byte[] body, string commit)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            response.Headers.TryAddWithoutValidation("X-Repo-Commit", commit);
            return response;
        }

        public static string Listing(string commit, byte[] weight, byte[]? projector)
        {
            var siblings = new List<string>
            {
                Sibling(Infra.FileName, weight)
            };
            if (projector is not null)
            {
                siblings.Add(Sibling(ProjectorFile, projector));
            }

            return $$"""{ "id": "{{Infra.RepoId}}", "sha": "{{commit}}", "gated": false, "siblings": [ {{string.Join(", ", siblings)}} ] }""";
        }

        private static string Sibling(string fileName, byte[] bytes) =>
            $$"""{ "rfilename": "{{fileName}}", "size": {{bytes.Length}}, "lfs": { "sha256": "{{SafetensorsHubFake.Sha256(bytes)}}", "size": {{bytes.Length}} } }""";

        public static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

        // Lists the head on the default branch, but serves only the pinned commit's bytes: a download at the head would 404.
        private static Func<HttpRequestMessage, HttpResponseMessage> PinnedOnly(string headJson, string pinnedJson) =>
            request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.Contains("/api/models/", StringComparison.Ordinal))
                {
                    return Json(url.Contains($"/revision/{Pin}", StringComparison.Ordinal) ? pinnedJson : headJson);
                }

                if (!url.Contains($"/resolve/{Pin}/", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return Bytes(url.EndsWith(ProjectorFile, StringComparison.Ordinal) ? PinnedProjector : PinnedWeight, Pin);
            };
    }
}
