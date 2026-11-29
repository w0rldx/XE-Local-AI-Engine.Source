namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Net.Http.Headers;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A partial written at one commit is never resumed or committed when the caller asks for another commit, even when the
///     two versions of the file have the same name and size and no digest tells them apart.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class HfDownloadClientPinnedResumeTests : IDisposable
{
    private const int Size = 10;
    private const string CommitA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CommitB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string CdnHost = "cdn-lfs.example.test";
    private static readonly byte[] BytesAtA = [.. Enumerable.Repeat((byte)0xAA, Size)];
    private static readonly byte[] BytesAtB = [.. Enumerable.Repeat((byte)0xBB, Size)];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-hf-pin-" + Guid.NewGuid().ToString("N"));

    private string Destination => Path.Combine(_root, "model.gguf");

    private string Part => Destination + HfDownloadClient.PartSuffix;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task APullInterruptedAtOneCommit_IsNotResumedByAPullAtAnother()
    {
        var interrupted = true;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => Serve(request, ref interrupted));
        var client = Client(handler);

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => DownloadAsync(client, CommitA));
        AssertEx.True(File.Exists(Part), "The interrupted pull at the first commit left a resumable partial.");

        var result = await DownloadAsync(client, CommitB);

        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(BytesAtB), "Only the requested commit's bytes are committed.");
        AssertEx.Equal(CommitB, result.ResolvedRevision);
    }

    [Test]
    public async Task ACompletePartialFromOneCommit_IsNotCommittedForAPullAtAnother()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, BytesAtA);
        HfDownloadClient.RecordCompletePartial(Part, Size, CommitA);
        var interrupted = false;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => Serve(request, ref interrupted));

        var result = await DownloadAsync(Client(handler), CommitB);

        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(BytesAtB), "The other commit's complete partial is fetched again, not committed.");
        AssertEx.Equal(CommitB, result.ResolvedRevision);
    }

    [Test]
    public async Task ACompletePartialFromTheRequestedCommit_IsCommittedWithoutADownload()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, BytesAtB);
        HfDownloadClient.RecordCompletePartial(Part, Size, CommitB);
        var interrupted = false;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => Serve(request, ref interrupted));

        var result = await DownloadAsync(Client(handler), CommitB);

        AssertEx.True(handler.Requests.All(static request => request.Range is null), "No byte range was requested for a partial the pin vouches for.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(BytesAtB));
    }

    [Test]
    [Arguments(CommitB)]
    [Arguments(null)]
    public async Task APinnedPullInterruptedBehindACdnThatNamesNoCommit_ResumesOnlyTheRemainingBytes(string? hubStates)
    {
        var interrupted = true;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => ServeThroughCdn(request, hubStates, cdnStates: null, ref interrupted));
        var client = Client(handler);
        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => DownloadAsync(client, CommitB));
        var firstRun = handler.Requests.Count;

        var result = await DownloadAsync(client, CommitB);

        AssertEx.True(handler.Requests.Skip(firstRun).All(static request => request.Range == "bytes=4-"), "Only the bytes after the kept prefix are requested.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(BytesAtB));
        AssertEx.Equal(CommitB, result.ResolvedRevision);
    }

    [Test]
    public async Task AParallelPinnedPullBehindACdnThatNamesNoCommit_ResumesThePartialRecordedAtThePin()
    {
        // Two chunks of five bytes: the first is complete, the second holds two bytes.
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, [.. BytesAtB[..7], 0, 0, 0]);
        await File.WriteAllTextAsync(Part + HfDownloadClient.RangeSidecarSuffix, "3 10 " + CommitB + " 5 2");
        var interrupted = false;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => ServeThroughCdn(request, hubStates: null, cdnStates: null, ref interrupted));

        var result = await DownloadAsync(Client(handler, connections: 2), CommitB);

        AssertEx.True(handler.Requests.All(static request => request.Range is "bytes=0-0" or "bytes=7-9"), "Only the probe and the second chunk's remainder are requested.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(BytesAtB));
    }

    [Test]
    [Arguments(CommitA, null, 1)]
    [Arguments(CommitB, CommitA, 1)]
    [Arguments(CommitA, null, 2)]
    [Arguments(CommitB, CommitA, 2)]
    public async Task APinnedPullWhoseRedirectChainNamesAnotherCommit_IsRefusedBeforeAnyByteIsWritten(string hubStates, string? cdnStates, int connections)
    {
        var interrupted = false;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => ServeThroughCdn(request, hubStates, cdnStates, ref interrupted));

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => DownloadAsync(Client(handler, connections), CommitB));

        AssertEx.False(File.Exists(Destination), "Nothing is committed under the caller's pin.");
        AssertEx.False(File.Exists(Part), "No partial is written for another commit's answer.");
    }

    // The Hub answers every resolve with a redirect to a CDN, naming the commit only where the arguments say so; the CDN serves the second
    // commit's bytes, and the first whole-file answer may end early to leave a partial behind.
    private static HttpResponseMessage ServeThroughCdn(HttpRequestMessage request, string? hubStates, string? cdnStates, ref bool interrupted)
    {
        HttpResponseMessage response;
        if (!string.Equals(request.RequestUri!.Host, CdnHost, StringComparison.Ordinal))
        {
            response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri($"https://{CdnHost}/blobs/model");
            if (hubStates is not null)
            {
                response.Headers.TryAddWithoutValidation("X-Repo-Commit", hubStates);
            }

            return response;
        }

        if (request.Headers.Range?.Ranges.Single() is { From: { } from } range)
        {
            var to = range.To ?? Size - 1;
            var content = new ByteArrayContent(BytesAtB[(int)from..((int)to + 1)]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Size);
            response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = content
            };
        }
        else
        {
            response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = interrupted ? SafetensorsHubFake.Unsized(BytesAtB[..4]) : new ByteArrayContent(BytesAtB)
            };
            interrupted = false;
        }

        if (cdnStates is not null)
        {
            response.Headers.TryAddWithoutValidation("X-Repo-Commit", cdnStates);
        }

        return response;
    }

    // Each commit serves its own bytes and names itself; the first whole-file answer may end early to leave a partial behind.
    private static HttpResponseMessage Serve(HttpRequestMessage request, ref bool interrupted)
    {
        var atA = request.RequestUri!.AbsolutePath.Contains("/resolve/" + CommitA + "/", StringComparison.Ordinal);
        var bytes = atA ? BytesAtA : BytesAtB;
        HttpResponseMessage response;
        if (request.Headers.Range?.Ranges.Single() is { From: { } from } range)
        {
            var to = range.To ?? Size - 1;
            var content = new ByteArrayContent(bytes[(int)from..((int)to + 1)]);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Size);
            response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = content
            };
        }
        else if (request.Method == HttpMethod.Head)
        {
            response = new HttpResponseMessage(HttpStatusCode.OK);
        }
        else
        {
            response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = interrupted ? SafetensorsHubFake.Unsized(bytes[..4]) : new ByteArrayContent(bytes)
            };
            interrupted = false;
        }

        response.Headers.TryAddWithoutValidation("X-Repo-Commit", atA ? CommitA : CommitB);
        return response;
    }

    private Task<HfDownloadResult> DownloadAsync(HfDownloadClient client, string revision) =>
        client.DownloadAsync("org/model", "model.gguf", revision, "org/model", Destination, Size, expectedSha256: null, progress: null, CancellationToken.None);

#pragma warning disable CA2000 // In-memory client owned by the returned download client; the test's using disposes the handler.
    private HfDownloadClient Client(GgufStoreTestInfrastructure.ScriptedHandler handler, int connections = 1)
    {
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.MaxDownloadRetries = 0;
        options.DownloadConnections = connections;
        options.ParallelDownloadMinimumBytes = 1;
        return GgufStoreTestInfrastructure.DownloadClient(new HttpClient(handler, disposeHandler: false), GgufStoreTestInfrastructure.NoTokenStore(),
            GgufStoreTestInfrastructure.AbundantSpace(), options);
    }
#pragma warning restore CA2000
}
