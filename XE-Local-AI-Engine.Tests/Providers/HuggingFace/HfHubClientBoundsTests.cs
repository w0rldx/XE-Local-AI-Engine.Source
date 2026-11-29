namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Text;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The Hub client reads a JSON answer only up to 32 MiB, whether the size is announced or only streamed, and not past
///     the read-idle bound or the overall read-time bound.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class HfHubClientBoundsTests
{
    private const string Detail = """{"id":"Qwen/Qwen3-4B","sha":"0123456789abcdef0123456789abcdef01234567","siblings":[]}""";

    [Test]
    public async Task ADetailAnnouncedAbove32MiB_IsDroppedWithoutReadingItsBody()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ =>
            {
                var content = new StreamContent(new UnreadableStream());
                content.Headers.ContentLength = HfHubClient.MaxJsonBytes + 1;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = content
                };
            }
        };

        AssertEx.Null(await hub.HubClient().GetRepoAsync("Qwen/Qwen3-4B", CancellationToken.None));
    }

    [Test]
    public async Task AnUnsizedDetailLongerThan32MiB_IsDropped()
    {
        // Valid JSON padded with whitespace: only the cap, not a parse error, can turn it away.
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Unsized(Padded(33L * 1024 * 1024))
            }
        };

        AssertEx.Null(await hub.HubClient().GetRepoAsync("Qwen/Qwen3-4B", CancellationToken.None));
    }

    [Test]
    public async Task AnUnsizedDetailUnderTheCap_StillParses()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Unsized(Padded(1024 * 1024))
            }
        };

        var detail = AssertEx.NotNull(await hub.HubClient().GetRepoAsync("Qwen/Qwen3-4B", CancellationToken.None));
        AssertEx.Equal("Qwen/Qwen3-4B", detail.CanonicalId);
    }

    [Test]
    public async Task AListingLongerThan32MiB_IsEmpty()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Unsized(Encoding.UTF8.GetBytes("[" + new string(' ', 33 * 1024 * 1024) + """{"id":"Qwen/Qwen3-4B"}]"""))
            }
        };

        var models = await hub.HubClient().ListModelsAsync(new HubListQuery
        {
            Sort = "downloads"
        }, CancellationToken.None);

        AssertEx.Empty(models);
    }

    [Test]
    public async Task ADetailBodyThatStallsAfterTheHeaders_FailsAsARequestFailure_BeforeTheCallerGivesUp()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Stalled()
            }
        };
        var options = SafetensorsHubFake.Options();
        options.DownloadReadIdleTimeoutSeconds = 1;
        // A failure deadline only: the read-idle bound must end the read long before it.
        using var caller = new CancellationTokenSource(TestBudgets.Contended);

        _ = await AssertEx.ThrowsAsync<HttpRequestException>(() => hub.HubClient(options).GetRepoUncachedAsync("Qwen/Qwen3-4B", caller.Token));

        AssertEx.False(caller.IsCancellationRequested);
    }

    [Test]
    [Arguments(30)]
    [Arguments(0)]
    public async Task ADetailThatKeepsTrickling_FailsOnceTheOverallBoundPasses_WhateverTheIdleBound(int idleSeconds)
    {
        // Every read delivers a byte inside the idle window, so only the overall bound can stop it; 0 switches the idle bound off.
        var time = new ManualTimeProvider();
        using var hub = new SafetensorsHubFake
        {
            Override = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new TricklingStream(Encoding.UTF8.GetBytes(Detail), time))
            }
        };
        var options = SafetensorsHubFake.Options();
        options.DownloadReadIdleTimeoutSeconds = idleSeconds;

        _ = await AssertEx.ThrowsAsync<HttpRequestException>(() => hub.HubClient(options, time).GetRepoUncachedAsync("Qwen/Qwen3-4B", CancellationToken.None));
    }

    [Test]
    public async Task ADetailBodyThatDropsAfterPartialJson_FailsAsARequestFailure()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DroppingStream(onDrop: null))
            }
        };

        var failure = await AssertEx.ThrowsAsync<HttpRequestException>(() => hub.HubClient().GetRepoUncachedAsync("Qwen/Qwen3-4B", CancellationToken.None));

        AssertEx.True(failure.InnerException is IOException, "The dropped connection is kept as the cause.");
    }

    [Test]
    public async Task AListingBodyThatDropsAfterPartialJson_FailsAsARequestFailure()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DroppingStream(onDrop: null))
            }
        };

        _ = await AssertEx.ThrowsAsync<HttpRequestException>(() => hub.HubClient().ListModelsAsync(new HubListQuery
        {
            Sort = "downloads"
        }, CancellationToken.None));
    }

    [Test]
    public async Task ADropThatFollowsTheCallersCancellation_StaysACancellation()
    {
        using var caller = new CancellationTokenSource();
        using var hub = new SafetensorsHubFake
        {
            Override = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DroppingStream(caller.Cancel))
            }
        };

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => hub.HubClient().GetRepoUncachedAsync("Qwen/Qwen3-4B", caller.Token));
    }

    private static byte[] Padded(long totalBytes)
    {
        var bytes = new byte[totalBytes];
        Array.Fill(bytes, (byte)' ');
        Encoding.UTF8.GetBytes(Detail).CopyTo(bytes, 0);
        return bytes;
    }

    // Hands out one byte per read and moves the clock 10 s, as a server that trickles an answer far slower than it should.
    private sealed class TricklingStream : MemoryStream
    {
        private readonly ManualTimeProvider _time;

        public TricklingStream(byte[] bytes, ManualTimeProvider time)
            : base(bytes)
        {
            _time = time;
        }

        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // Hands out the first half of the detail, then fails the next read as a connection dropped after the headers would, after onDrop.
    private sealed class DroppingStream : MemoryStream
    {
        private readonly Action? _onDrop;

        public DroppingStream(Action? onDrop)
            : base(Encoding.UTF8.GetBytes(Detail[..(Detail.Length / 2)]))
        {
            _onDrop = onDrop;
        }

        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                return read;
            }

            _onDrop?.Invoke();
            throw new IOException("The response ended prematurely.");
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // Proves the announced size alone refused the answer: any read of the body fails the test.
    private sealed class UnreadableStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("The body of an oversized answer was read.");

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
