namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The per-file write ceiling of the download client: a file with a declared size never grows past it, whatever the
///     server announces or streams, on the single-stream, ranged-fallback and resume paths.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class HfDownloadClientBoundsTests : IDisposable
{
    private const int Declared = 10;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-hf-bounds-" + Guid.NewGuid().ToString("N"));

    private string Destination => Path.Combine(_root, "model.safetensors");

    private string Part => Destination + HfDownloadClient.PartSuffix;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task AContentLengthAboveTheDeclaredSize_IsRefusedBeforeAnyByteIsWritten()
    {
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => Ok(new ByteArrayContent(new byte[Declared + 1])));

        await AssertStoppedAsync(handler);

        AssertEx.False(File.Exists(Part), "Nothing was staged for a body announced above the declared size.");
    }

    [Test]
    public async Task AnUnsizedBodyThatOverruns_IsStoppedAtTheDeclaredSize()
    {
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => Ok(SafetensorsHubFake.Unsized(new byte[Declared * 3])));

        await AssertStoppedAsync(handler);

        AssertEx.True(!File.Exists(Part) || new FileInfo(Part).Length <= Declared);
    }

    [Test]
    public async Task AnUnderreportedContentLength_IsStoppedAtTheDeclaredSize()
    {
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) =>
        {
            var content = SafetensorsHubFake.Unsized(new byte[Declared * 3]);
            content.Headers.ContentLength = Declared;
            return Ok(content);
        });

        await AssertStoppedAsync(handler);

        AssertEx.True(!File.Exists(Part) || new FileInfo(Part).Length <= Declared);
    }

    [Test]
    public async Task ABodyThatOverrunsRightAfterTheDeclaredSize_LeavesNothingTheRetryCouldCommitUnread()
    {
        // The first read lands exactly the declared size, the next one is the overrun; no digest is known to catch a short publish.
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) =>
            Ok(index == 0 ? SafetensorsHubFake.Chunked(payload.Concat(new byte[Declared]).ToArray(), Declared) : new ByteArrayContent(payload)));
        var client = Client(handler);

        await AssertStoppedAsync(client);
        AssertEx.False(File.Exists(Part) || File.Exists(Part + HfDownloadClient.RangeSidecarSuffix), "The overrun's prefix and its cursor are gone.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "The retry fetched the body again instead of committing the first attempt's prefix.");
        AssertEx.True(handler.Requests[1].Range is null, "The retry starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload));
    }

    [Test]
    public async Task ABodyThatFailsRightAfterTheDeclaredSize_IsFetchedAgainRatherThanCommittedUnended()
    {
        // The first body reaches exactly the declared size, then the connection drops before EOF; no digest is known to catch a wrong publish.
        var reads = 0;
        var unended = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 100)).ToArray();
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();

        void DropAfterFirstRead()
        {
            if (++reads == 2)
            {
                throw new IOException("Connection reset before EOF.");
            }
        }

        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) =>
            Ok(index == 0 ? SafetensorsHubFake.Chunked(unended, Declared, DropAfterFirstRead) : new ByteArrayContent(payload)));
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.MaxDownloadRetries = 0;
        var client = Client(handler, options);

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason, "The drop is transient, so a real caller retries.");
        AssertEx.Equal(Declared - 1L, PersistedCursor(), "A full-length partial whose EOF was never read is recorded short of complete, so the retry cannot commit it unread.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "The retry fetched the body again.");
        AssertEx.True(handler.Requests[1].Range is null, "The retry starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload), "The committed bytes come from the response that reached EOF.");
    }

    [Test]
    public async Task ARangedOriginAnnouncingALargerFile_FallsBackAndIsStopped()
    {
        // The range probe sees a total other than the declared size, so the parallel path steps aside; the single stream must still refuse.
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (request, _) =>
        {
            if (request.Headers.Range is null)
            {
                return Ok(new ByteArrayContent(new byte[Declared + 5]));
            }

            var probe = new ByteArrayContent(new byte[1]);
            probe.Headers.ContentRange = new ContentRangeHeaderValue(from: 0, to: 0, length: Declared + 5);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = probe
            };
        });
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.ParallelDownloadMinimumBytes = 1;
        options.DownloadConnections = 2;

        await AssertStoppedAsync(handler, options);

        AssertEx.False(File.Exists(Destination));
    }

    [Test]
    public async Task APartialLongerThanTheDeclaredSize_IsNotResumed()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, new byte[Declared * 3]);
        // A record that vouches for the oversized partial, as an unbounded earlier write would have left it.
        await File.WriteAllTextAsync(Part + HfDownloadClient.RangeSidecarSuffix, $"3 {Declared} - {Declared * 3}");
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)value).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Ok(new ByteArrayContent(payload)));

        var result = await Client(handler).DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.Equal(Declared, (int)result.SizeBytes);
        AssertEx.True((await File.ReadAllBytesAsync(Destination)).SequenceEqual(payload));
        AssertEx.True(handler.Requests.All(static request => request.Range is null), "The oversized partial is refetched from byte 0, never appended to.");
    }

    [Test]
    public async Task AFullLengthCursorFromBeforeTheEndWasConfirmed_IsFetchedAgainRatherThanCommitted()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, new byte[Declared]);
        // A full-length v2 record: that format also wrote it before EOF, so without a digest nothing vouches for these bytes.
        await File.WriteAllTextAsync(Part + HfDownloadClient.RangeSidecarSuffix, $"2 {Declared} - {Declared}");
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Ok(new ByteArrayContent(payload)));

        var result = await Client(handler).DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 1, handler.CallCount, "The body was fetched instead of the partial being committed unread.");
        AssertEx.True(handler.Requests[0].Range is null, "The refetch starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload));
    }

    [Test]
    public async Task TheCheckpointAtTheDeclaredSize_NeverRecordsACompleteCursorWhileTheEndIsUnread()
    {
        // The client's checkpoint interval: the body reaches it, and the declared size, on the same write.
        const int declared = 8 * 1024 * 1024;
        var first = new byte[declared];
        first.AsSpan().Fill(0x11);
        var payload = new byte[declared];
        payload.AsSpan().Fill(0x22);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) =>
            Ok(index == 0 ? SafetensorsHubFake.StallingAfter(first, stalled) : new ByteArrayContent(payload)));
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.DownloadConnections = 1;
        options.DownloadReadIdleTimeoutSeconds = 0;
        var client = Client(handler, options);
        using var crash = new CancellationTokenSource();

        var download = client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, declared, expectedSha256: null, progress: null, crash.Token);
        await stalled.Task;

        // The process could stop here, with the read after the last byte still pending.
        AssertEx.Equal((long)declared, new FileInfo(Part).Length, "Every declared byte is on disk.");
        AssertEx.True(PersistedCursor() < declared, "No complete cursor is on disk before EOF was read.");
        await crash.CancelAsync();
        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => download);

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "The restart fetched the body again.");
        AssertEx.True(handler.Requests[1].Range is null, "The restart starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload), "The committed bytes come from the response that reached EOF.");
    }

    [Test]
    public async Task AVersion2Sidecar_IsDiscarded_SoEvenAShortPrefixIsFetchedAgain()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, new byte[4]);
        await File.WriteAllTextAsync(Part + HfDownloadClient.RangeSidecarSuffix, "2 10 - 4");
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Ok(new ByteArrayContent(payload)));

        var result = await Client(handler).DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.True(handler.Requests.All(static request => request.Range is null), "A version 2 record vouches for nothing, so the prefix is not resumed.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload));
    }

    [Test]
    public async Task ABodyThatEndsShortOfTheDeclaredSize_IsNeverCommitted_AndTheRetryResumesIt()
    {
        const int shortBy = 3;
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            if (request.Headers.Range?.Ranges.Single().From is not { } from)
            {
                // No Content-Length: the body ends cleanly, short of the declared size.
                return Ok(SafetensorsHubFake.Chunked(payload[..^shortBy], Declared));
            }

            var rest = new ByteArrayContent(payload[(int)from..]);
            rest.Headers.ContentRange = new ContentRangeHeaderValue(from, Declared - 1, Declared);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = rest
            };
        });
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.MaxDownloadRetries = 0;
        var client = Client(handler, options);

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason, "An early end is transient, so a real caller retries.");
        AssertEx.False(File.Exists(Destination), "A short body is never committed.");
        AssertEx.Equal(Declared - (long)shortBy, PersistedCursor(), "The prefix stays resumable.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.Equal(string.Create(CultureInfo.InvariantCulture, $"bytes={Declared - shortBy}-"), handler.Requests[1].Range, "The retry resumes from the prefix.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload));
    }

    [Test]
    public async Task AResumeAnsweredWithTheSavedPrefixAgain_IsNeverAppended_AndTheRetryStartsOver()
    {
        const int saved = Declared / 2;
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) =>
        {
            if (index == 1)
            {
                // Answers the resume with bytes 0..saved-1 again: same length as the rest, so only the range says it is wrong.
                var duplicate = new ByteArrayContent(payload[..saved]);
                duplicate.Headers.ContentRange = new ContentRangeHeaderValue(from: 0, saved - 1, Declared);
                return new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = duplicate
                };
            }

            return Ok(index == 0 ? SafetensorsHubFake.Chunked(payload[..saved], Declared) : new ByteArrayContent(payload));
        });
        var client = ClientWithoutRetries(handler);
        await AssertTransientAsync(client);

        await AssertTransientAsync(client);
        AssertEx.Equal(string.Create(CultureInfo.InvariantCulture, $"bytes={saved}-"), handler.Requests[1].Range, "The second attempt resumed the short prefix.");
        AssertEx.False(File.Exists(Part) || File.Exists(Part + HfDownloadClient.RangeSidecarSuffix), "The prefix and its cursor are dropped.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.True(handler.Requests[2].Range is null, "The retry starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload), "No duplicated prefix was committed.");
    }

    [Test]
    public async Task APartialContentAnswerToAWholeFileRequest_IsNeverWrittenAtByteZero()
    {
        const int shiftedFrom = 3;
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, index) =>
        {
            var from = index == 0 ? shiftedFrom : request.Headers.Range?.Ranges.Single().From;
            if (from is not { } start)
            {
                return Ok(new ByteArrayContent(payload));
            }

            var rest = new ByteArrayContent(payload[(int)start..]);
            rest.Headers.ContentRange = new ContentRangeHeaderValue(start, Declared - 1, Declared);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = rest
            };
        });
        var client = ClientWithoutRetries(handler);

        await AssertTransientAsync(client);
        AssertEx.False(File.Exists(Part), "The tail was not staged as if it began the file.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None);

        AssertEx.True(handler.Requests[1].Range is null, "The retry starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload));
    }

    [Test]
    public async Task WithNoDeclaredSize_TheBodyIsWrittenWhole()
    {
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => Ok(new ByteArrayContent(new byte[Declared * 3])));

        var result = await Client(handler).DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null, progress: null,
            CancellationToken.None);

        AssertEx.Equal(Declared * 3, (int)result.SizeBytes, "A lane that declares no size keeps its unbounded behaviour.");
    }

    [Test]
    public async Task WithNoDeclaredSize_AWholeFileBodyThatEndsShortOfItsContentLength_IsNeverCommitted_AndTheRetryResumesIt()
    {
        const int shortBy = 3;
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            if (request.Headers.Range?.Ranges.Single().From is not { } from)
            {
                // The headers promise the whole file; the body ends cleanly before it.
                var whole = SafetensorsHubFake.Chunked(payload[..^shortBy], Declared);
                whole.Headers.ContentLength = Declared;
                return Ok(whole);
            }

            var rest = SafetensorsHubFake.Chunked(payload[(int)from..], Declared);
            rest.Headers.ContentRange = new ContentRangeHeaderValue(from, Declared - 1, Declared);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = rest
            };
        });
        var client = ClientWithoutRetries(handler);

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null, progress: null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason, "An early end is transient, so a real caller retries.");
        AssertEx.False(File.Exists(Destination), "A body short of its own Content-Length is never committed.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null, progress: null,
            CancellationToken.None);

        AssertEx.Equal(string.Create(CultureInfo.InvariantCulture, $"bytes={Declared - shortBy}-"), handler.Requests[1].Range, "The retry resumes from the prefix.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload), "The resumed unsized download commits the whole file.");
    }

    [Test]
    public async Task WithNoDeclaredSize_AResumeThatAnnouncesASmallerTotal_IsNeverCommitted_AndTheRetryRefetchesFromByteZero()
    {
        const int firstTotal = 100;
        const int stoppedAt = 40;
        const int shorterTotal = 60;
        var first = Enumerable.Range(0, firstTotal).Select(static value => (byte)(value + 1)).ToArray();
        var shorter = Enumerable.Range(0, shorterTotal).Select(static value => (byte)(value + 101)).ToArray();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, index) =>
        {
            if (index == 0)
            {
                // The headers promise 100 bytes; the body ends cleanly after 40.
                var cut = SafetensorsHubFake.Chunked(first[..stoppedAt], firstTotal);
                cut.Headers.ContentLength = firstTotal;
                return Ok(cut);
            }

            if (request.Headers.Range?.Ranges.Single().From is not { } from)
            {
                return Ok(new ByteArrayContent(shorter));
            }

            var rest = new ByteArrayContent(shorter[(int)from..]);
            rest.Headers.ContentRange = new ContentRangeHeaderValue(from, shorterTotal - 1, shorterTotal);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = rest
            };
        });
        var client = ClientWithoutRetries(handler);

        await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null, progress: null, CancellationToken.None));
        var refused = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null, progress: null, CancellationToken.None));

        AssertEx.Equal(string.Create(CultureInfo.InvariantCulture, $"bytes={stoppedAt}-"), handler.Requests[1].Range, "The second attempt resumed the prefix.");
        AssertEx.Equal(HuggingFaceDownloadFailure.Network, refused.Reason, "A different total is transient, so a real caller retries.");
        AssertEx.False(File.Exists(Destination), "A resume announcing a smaller total than the first response is never committed.");
        AssertEx.False(File.Exists(Part) || File.Exists(Part + HfDownloadClient.RangeSidecarSuffix), "The prefix and its record are dropped.");

        var result = await client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null, progress: null,
            CancellationToken.None);

        AssertEx.True(handler.Requests[2].Range is null, "The retry starts from byte 0.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(shorter), "Only the refetched file is committed, with no spliced prefix.");
    }

    [Test]
    public async Task WithNoDeclaredSize_APartialWhoseRecordPredatesTheAnnouncedTotal_IsRefetchedFromByteZero()
    {
        var payload = Enumerable.Range(0, Declared).Select(static value => (byte)(value + 1)).ToArray();
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Part, payload[..4]);
        // An older record of an unsized partial: it kept the declared size (0), not the total its first response announced.
        await File.WriteAllTextAsync(Part + HfDownloadClient.RangeSidecarSuffix, "3 0 - 4");
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Ok(new ByteArrayContent(payload)));

        var result = await ClientWithoutRetries(handler).DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, expectedSizeBytes: 0, expectedSha256: null,
            progress: null, CancellationToken.None);

        AssertEx.True(handler.Requests.Single().Range is null, "A record with no announced total is not resumed.");
        AssertEx.True((await File.ReadAllBytesAsync(result.LocalPath)).SequenceEqual(payload));
    }

    private HfDownloadClient ClientWithoutRetries(GgufStoreTestInfrastructure.ScriptedHandler handler)
    {
        var options = GgufStoreTestInfrastructure.Options(_root);
        options.MaxDownloadRetries = 0;
        return Client(handler, options);
    }

    private async Task AssertTransientAsync(HfDownloadClient client)
    {
        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None));

        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason, "The failure is transient, so a real caller retries.");
        AssertEx.False(File.Exists(Destination), "Nothing was committed.");
    }

    private long PersistedCursor() =>
        long.Parse(File.ReadAllText(Part + HfDownloadClient.RangeSidecarSuffix).Split(' ')[^1], CultureInfo.InvariantCulture);

    private Task AssertStoppedAsync(GgufStoreTestInfrastructure.ScriptedHandler handler, HuggingFaceOptions? options = null) =>
        AssertStoppedAsync(Client(handler, options));

    private async Task AssertStoppedAsync(HfDownloadClient client)
    {
        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            client.DownloadAsync("org/model", "model.safetensors", "main", "org/model", Destination, Declared, expectedSha256: null, progress: null, CancellationToken.None));

        AssertEx.Equal(HuggingFaceDownloadFailure.HashMismatch, failure.Reason, "An overrun is not transient and is never retried.");
        AssertEx.False(File.Exists(Destination));
    }

#pragma warning disable CA2000 // In-memory client owned by the returned download client; the test's using disposes the handler.
    private HfDownloadClient Client(GgufStoreTestInfrastructure.ScriptedHandler handler, HuggingFaceOptions? options = null) =>
        GgufStoreTestInfrastructure.DownloadClient(new HttpClient(handler, disposeHandler: false), GgufStoreTestInfrastructure.NoTokenStore(), GgufStoreTestInfrastructure.AbundantSpace(),
            options ?? GgufStoreTestInfrastructure.Options(_root));
#pragma warning restore CA2000

    private static HttpResponseMessage Ok(HttpContent content) =>
        new(HttpStatusCode.OK)
        {
            Content = content
        };
}
