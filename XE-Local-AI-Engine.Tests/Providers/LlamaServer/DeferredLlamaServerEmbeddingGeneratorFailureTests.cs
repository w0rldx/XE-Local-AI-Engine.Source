namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.AI;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Pins the transport-failure translation in <see cref="DeferredLlamaServerEmbeddingGenerator" />: every failure it
///     can produce must land in the single <see cref="HttpRequestException" /> / <see cref="IOException" /> set that both
///     the knowledge-ingestion pipeline and the playbook ranker's lexical fallback already catch.
/// </summary>
/// <remarks>
///     <para>
///         REGRESSION. A non-2xx from llama-server surfaces as
///         <c>System.ClientModel.ClientResultException</c> — the MEAI OpenAI adapter's own type — which no other catch
///         set matches. Unmapped, it escapes <c>KnowledgeChunkEmbedder</c>'s handler, escapes the ranker's, and reaches
///         <c>KnowledgeIngestionService</c>'s catch-all, where every document is stamped
///         "Ingestion failed unexpectedly. Retry the upload." and the log records only the type NAME: a
///         100%-reproducible failure with no status, no server response, and no failing step recorded anywhere.
///     </para>
///     <para>
///         These tests run against a real loopback <see cref="HttpListener" /> rather than a mocked adapter, because the
///         failure lives in what the SDK does with a real HTTP response — a hand-thrown exception would prove
///         nothing about the shape the SDK actually raises.
///     </para>
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class DeferredLlamaServerEmbeddingGeneratorFailureTests
{
    private const string EmbedModel = "nomic-embed-text-v1.5";

    // The verbatim body a llama-server returns when a pooled embedding input exceeds the physical batch size. This is
    // the failure that breaks knowledge-base ingestion, captured from a nomic-embed-text-v1.5 server.
    private const string OversizedInputBody =
        """{"error":{"code":500,"message":"input (678 tokens) is too large to process. increase the physical batch size (current batch size: 512)","type":"server_error"}}""";

    [Test]
    public async Task GenerateAsync_WhenServerReturns500_ThrowsHttpRequestExceptionCarryingStatusAndServerDetail()
    {
        using var server = StubServer.Returning(HttpStatusCode.InternalServerError, OversizedInputBody);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(SupervisorFor(server),
            "nomic-embed-text-v1.5",
            TimeSpan.FromSeconds(30));

        var exception = await AssertEx.ThrowsAsync<HttpRequestException>(() =>
            generator.GenerateAsync(["search_document: some chunk text"]));

        // The status must survive: KnowledgeChunkEmbedder keys "the server answered and rejected this" off StatusCode
        // being non-null, and reports a DIFFERENT, accurate reason for it than for an unreachable provider.
        AssertEx.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);

        // The server's own diagnostic must reach the message — omitting it is what made this undiagnosable. It is
        // llama-server's error text, never the caller's input, so it carries no document content.
        AssertEx.True(exception.Message.Contains("physical batch size", StringComparison.Ordinal),
            $"Expected llama-server's response detail in the message, got: {exception.Message}");
        AssertEx.True(exception.Message.Contains("500", StringComparison.Ordinal),
            $"Expected the HTTP status in the message, got: {exception.Message}");
    }

    [Test]
    public async Task GenerateAsync_WhenServerReturns400_ThrowsHttpRequestException_NotClientResultException()
    {
        // Any non-2xx, not just 500 — the SDK raises the same ClientResultException for all of them.
        using var server = StubServer.Returning(HttpStatusCode.BadRequest, """{"error":{"message":"bad request"}}""");
        using var generator = new DeferredLlamaServerEmbeddingGenerator(SupervisorFor(server),
            "nomic-embed-text-v1.5",
            TimeSpan.FromSeconds(30));

        var exception = await AssertEx.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(["chunk"]));

        AssertEx.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Test]
    public void EmbeddingAdapter_InvalidationRetainsActiveBatches()
    {
        var generator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        using var cache = new LlamaServerAdapterCache<IEmbeddingGenerator<string, Embedding<float>>>(_ => generator);
        using (var batch = cache.Acquire(new Uri("http://localhost/v1"), CancellationToken.None))
        {
            using var other = AssertEx.NotNull(cache.AcquireCurrent());
            cache.Invalidate(batch);
            AssertEx.Null(cache.AcquireCurrent());
            generator.DidNotReceive().Dispose();
        }

        generator.Received(1).Dispose();
    }

    [Test]
    public async Task GenerateAsync_WhenServerSucceeds_ReturnsVectors()
    {
        // The positive control: the translation must not swallow or reshape a successful round-trip.
        using var server = StubServer.Returning(HttpStatusCode.OK,
            """{"object":"list","model":"m","usage":{"prompt_tokens":4,"total_tokens":4},"data":[{"object":"embedding","index":0,"embedding":[0.25,-0.5,0.75]}]}""");
        using var generator = new DeferredLlamaServerEmbeddingGenerator(SupervisorFor(server),
            "nomic-embed-text-v1.5",
            TimeSpan.FromSeconds(30));

        var embeddings = await generator.GenerateAsync(["chunk"]);

        AssertEx.Equal(expected: 1, embeddings.Count);
        AssertEx.Equal(expected: 3, embeddings[0].Vector.Length);
    }

    [Test]
    public async Task GenerateAsync_CachesTheAdapter_UntilTheServerIsGone_ThenReEnsuresOnTheNextCall()
    {
        // The generator binds ONE endpoint for its lifetime. That is safe today only because all four callers scope it to
        // a single document/search; without a self-heal seam a longer-lived caller would retry a dead address forever.
        // Mirrors DeferredLlamaServerChatClient.InvalidateInner — see DeferredLlamaServerChatClientServerGoneTests.
        // The two stub servers answer with DIFFERENT vector widths, which is how each assertion identifies the endpoint
        // that actually served the call without reaching into the generator's private state.
        var original = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        using var replacement = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.5,-0.25]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = original.BaseAddress,

            // A warm, registered process — which is what a cached adapter is supposed to be pointing at. Without a
            // lease the generator treats a cached adapter as unresolved and re-ensures, which is a different test.
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease)
        };

        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(30));

        AssertEx.Equal(expected: 3, (await generator.GenerateAsync(["chunk"]))[0].Vector.Length);

        // Move the endpoint the supervisor hands out. A call that still lands on the ORIGINAL server proves the adapter
        // is cached — the deferred start is per generator, not a per-call endpoint resolution.
        supervisor.EnsureEndpoint = replacement.BaseAddress;
        AssertEx.Equal(expected: 3, (await generator.GenerateAsync(["chunk"]))[0].Vector.Length);

        // The process behind the cached endpoint goes away.
        original.Dispose();
        await AssertEx.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(["chunk"]));
        AssertEx.Equal(expected: 1, supervisor.ExitWaits.Count, "A server-gone failure must wait for the supervisor to observe the exit.");
        AssertEx.Equal((ModelRole.Embedding, 1), supervisor.ExitWaits[0]);

        // That failure must have dropped the adapter, so this call re-ensures and lands on the replacement.
        AssertEx.Equal(expected: 2, (await generator.GenerateAsync(["chunk"]))[0].Vector.Length);
    }

    [Test]
    public async Task GenerateAsync_WhenTheServerRejectsTheRequest_KeepsTheCachedAdapter()
    {
        // A non-2xx means the server ANSWERED: it is alive and its endpoint is still correct. Invalidating here would
        // turn every oversized-batch rejection into a needless respawn round-trip.
        using var rejecting = StubServer.Returning(HttpStatusCode.InternalServerError, OversizedInputBody);
        using var healthy = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.5,-0.25]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = rejecting.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease)
        };

        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(30));

        await AssertEx.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(["chunk"]));

        // Even with a healthy endpoint now on offer, the retained adapter must still be talking to the rejecting server —
        // a success here would mean the 500 had wrongly invalidated it.
        supervisor.EnsureEndpoint = healthy.BaseAddress;
        await AssertEx.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(["chunk"]));
        AssertEx.Empty(supervisor.ExitWaits);
    }

    [Test]
    public async Task GenerateAsync_WhenTheCallerCancelled_KeepsTheCachedAdapter_EvenOnAServerGoneShape()
    {
        // A request the CALLER aborted tears its connection down in shapes IsServerGone matches (a reset socket, "the
        // response ended prematurely"). Without the cancellation guard the chat client already carries, a cancelled
        // embedding is read as a dead server and throws away a perfectly live adapter — then the next call pays a
        // needless re-ensure round-trip through the supervisor.
        //
        // The failure is raised from the INPUT enumerable rather than over a socket: the cancellation and the
        // server-gone-shaped throw then happen on one thread in a fixed order, with no timer and no race between the
        // token registration (which would turn this into an OperationCanceledException) and the transport failure.
        using var original = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        using var replacement = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.5,-0.25]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = original.BaseAddress,

            // A warm, registered process — without a lease the generator treats a cached adapter as unresolved and
            // re-ensures on its own, which would mask what this test is looking at.
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease)
        };

        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(30));

        // Warm the cache: the adapter is now bound to `original`.
        AssertEx.Equal(expected: 3, (await generator.GenerateAsync(["chunk"]))[0].Vector.Length);

        using var cts = new CancellationTokenSource();
        var failure = await AssertEx.ThrowsAsync<IOException>(() =>
            generator.GenerateAsync(new CancellingServerGoneInput(cts), options: null, cts.Token));

        // The exception must propagate exactly as before — neither swallowed nor translated.
        AssertEx.True(failure.InnerException is SocketException, $"The original failure must reach the caller, got: {failure.InnerException}");

        // Move the endpoint the supervisor hands out. A call that still lands on the ORIGINAL server proves the
        // cancelled failure kept the adapter; landing on the replacement would mean it had been invalidated.
        supervisor.EnsureEndpoint = replacement.BaseAddress;
        AssertEx.Equal(expected: 3, (await generator.GenerateAsync(["chunk"]))[0].Vector.Length,
            "A caller cancellation must not be read as a dead server and drop the cached adapter.");
        AssertEx.Equal(expected: 1, supervisor.EnsureCalls,
            "Dropping the adapter would have forced a second ensure through the supervisor.");
    }

    /// <summary>
    ///     Embedding input that cancels the caller's token and then fails in a shape
    ///     <c>LlamaServerConnectionFailure.IsServerGone</c> matches — the two events the guard has to tell apart,
    ///     ordered deterministically on one thread. Enumerated by the SDK while it builds the request body, so the
    ///     throw comes out of the inner generator exactly where a transport failure would.
    /// </summary>
    private sealed class CancellingServerGoneInput : IEnumerable<string>
    {
        private readonly CancellationTokenSource _cts;

        public CancellingServerGoneInput(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public IEnumerator<string> GetEnumerator()
        {
            _cts.Cancel();
            throw new IOException("The connection was reset while the caller was cancelling.",
                new SocketException((int)SocketError.ConnectionReset));
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    [Test]
    public async Task GenerateAsync_WhenCapacityRefusesTheColdEmbedderLaunch_ThrowsIOException_ForTheLexicalFallback()
    {
        // A pooled-role capacity refusal must land in the same transport-failure set, so ingestion and the playbook ranker
        // fall back to lexical instead of failing on an exception type nobody catches.
        var admission = Substitute.For<ILlamaServerPooledLaunchAdmission>();
        admission.AdmitAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<CancellationToken>())
                 .Returns<Task<IDisposable?>>(_ => throw new LlamaRuntimeException("Not enough free memory to load the embedding model."));
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, pooledLaunchAdmission: admission);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(30));

        var exception = await AssertEx.ThrowsAsync<IOException>(() => generator.GenerateAsync(["chunk"]));

        await admission.Received(1).AdmitAsync("nomic-embed-text-v1.5", ModelRole.Embedding, Arg.Any<CancellationToken>());
        AssertEx.True(exception.InnerException is LlamaRuntimeException, "The capacity refusal must be the cause.");
        AssertEx.Equal(expected: 0, launcher.LaunchCount, "A refused launch never reaches the launcher.");
    }

    private static string EmbeddingResponseWith(string vector)
    {
        return $$"""{"object":"list","model":"m","usage":{"prompt_tokens":4,"total_tokens":4},"data":[{"object":"embedding","index":0,"embedding":{{vector}}}]}""";
    }

    // An embedding request held no lease at all, so ActiveLeases stayed 0, profiling's pre-spawn claim succeeded and
    // the removal tree-killed the live request.

    [Test]
    public async Task GenerateAsync_HoldsAnInferenceLeaseForTheEmbeddingRole_AndReleasesIt()
    {
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = new Uri("http://127.0.0.1:9/v1"),
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease)
        };
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(5));

        // Nothing listens on the endpoint, so the call fails at transport — the lease bracket around it is the point.
        await AssertEx.ThrowsAsync<Exception>(() => generator.GenerateAsync(["search_document: chunk"]));

        AssertEx.Contains(supervisor.LeasedRoles, ModelRole.Embedding);
        AssertEx.True(lease.Disposed, "The request-lifetime lease must be released when the request ends.");
    }

    [Test]
    public async Task GenerateAsync_WhenProfilingOwnsTheKey_ReEnsuresInsteadOfEmbeddingAgainstTheMeasurement()
    {
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = new Uri("http://127.0.0.1:9/v1")
        };
        supervisor.LeaseSequence.Enqueue(LlamaServerLeaseAcquisition.ProfilingOwned);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(5));

        await AssertEx.ThrowsAsync<Exception>(() => generator.GenerateAsync(["search_document: chunk"]));

        AssertEx.Equal(expected: 2, supervisor.EnsureCalls,
            "A profiling refusal must drop the cached adapter and re-ensure, not embed against the measurement process.");
    }

    [Test]
    public async Task GenerateAsync_WhenNoGrantFollowsTheEnsure_ReEnsuresBoundedThenDegradesWithoutSending()
    {
        // "Not running" after an ensure is a child gone before its lease, whose freed port another model or a measurement spawn commonly takes:
        // proceeding leaseless sends the document text there. Bounded like the model proxy, then the lexical-fallback transport failure.
        using var server = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.NotRunning
        };
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(30));

        _ = await AssertEx.ThrowsAsync<IOException>(() => generator.GenerateAsync(["search_document: chunk"]));

        AssertEx.Equal(expected: 4, supervisor.EnsureCalls, "One ensure plus the proxy's three re-ensures.");
        AssertEx.Equal(expected: 0, server.RequestCount, "No batch may go out without a lease on a supervised key.");
    }

    [Test]
    public async Task GenerateAsync_OnAConfiguredExternalAttachment_EmbedsLeaseless()
    {
        using var server = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.NotRunning,
            ExternallyAttached = true
        };
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(30));

        AssertEx.Equal(expected: 3, (await generator.GenerateAsync(["search_document: chunk"]))[0].Vector.Length);
        AssertEx.Equal(expected: 1, supervisor.EnsureCalls, "An external attachment has no process to lease, so nothing is retried.");
    }

    [Test]
    public async Task GenerateAsync_WhenTheModelMovesBetweenBatches_SendsTheNextBatchToTheGrantedEndpoint()
    {
        // The ordinary switch: after batch one the model is ejected, another model takes its port and the model respawns elsewhere. The cached
        // adapter still names the old port; the second batch's lease names the new one. Widths tell the two servers apart.
        using var oldPort = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        using var newPort = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.5,-0.25]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = oldPort.BaseAddress
        };
        supervisor.LeaseSequence.Enqueue(LlamaServerLeaseAcquisition.Granted(lease, EmbeddingEndpoint(oldPort.BaseAddress)));
        supervisor.LeaseSequence.Enqueue(LlamaServerLeaseAcquisition.Granted(lease, EmbeddingEndpoint(newPort.BaseAddress)));
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(30));

        AssertEx.Equal(expected: 3, (await generator.GenerateAsync(["batch one"]))[0].Vector.Length);
        AssertEx.Equal(expected: 2, (await generator.GenerateAsync(["batch two"]))[0].Vector.Length);

        AssertEx.Equal(expected: 1, oldPort.RequestCount, "The second batch must not reach the model now on the old port.");
        AssertEx.Equal(expected: 1, supervisor.EnsureCalls, "The grant names the endpoint; rebinding needs no new ensure.");
    }

    [Test]
    public async Task GenerateAsync_WhenTheModelMovesBetweenEnsureAndGrant_EmbedsAtTheGrantedEndpoint()
    {
        using var ensured = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        using var granted = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.5,-0.25]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = ensured.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease, EmbeddingEndpoint(granted.BaseAddress))
        };
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(30));

        AssertEx.Equal(expected: 2, (await generator.GenerateAsync(["chunk"]))[0].Vector.Length);
        AssertEx.Equal(expected: 0, ensured.RequestCount, "The ensured address may be another model's by the grant.");
        AssertEx.True(lease.Disposed, "The request-lifetime lease must be released when the request ends.");
    }

    private static LlamaServerEndpoint EmbeddingEndpoint(Uri address)
    {
        return new LlamaServerEndpoint
        {
            ModelName = EmbedModel,
            Role = ModelRole.Embedding,
            BaseAddress = address
        };
    }

    [Test]
    public async Task GenerateAsync_WhenProfilingNeverReleasesTheKey_DegradesToTheCallersTransportFailureSet()
    {
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = new Uri("http://127.0.0.1:9/v1"),
            LeaseAcquisition = LlamaServerLeaseAcquisition.ProfilingOwned
        };
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, "nomic-embed-text-v1.5", TimeSpan.FromSeconds(5));

        // IOException, not a bare throw: the ranker's lexical fallback and the ingestion pipeline both key off this set.
        _ = await AssertEx.ThrowsAsync<IOException>(() => generator.GenerateAsync(["search_document: chunk"]));
    }

    [Test]
    [Arguments(ModelResidencyIntent.Background, true)]
    [Arguments(ModelResidencyIntent.Interactive, false)]
    public async Task GenerateAsync_WhenEnsureIsVetoed_OnlyABackgroundGeneratorSeesTheTypedVeto(ModelResidencyIntent intent, bool typed)
    {
        var supervisor = MarkedSupervisor(new Uri("http://127.0.0.1:9/v1"), blocked: true);
        supervisor.EnsureRunningAsync(EmbedModel, ModelRole.Embedding, Arg.Any<CancellationToken>())
                  .ThrowsAsync(new OperatorEjectedException("The model was ejected by the operator."));
        supervisor.EnsureRunningAsync(EmbedModel, ModelRole.Embedding, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>())
                  .ThrowsAsync(new OperatorEjectedException("The model was ejected by the operator."));
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(5), intent);

        var failure = await AssertEx.ThrowsAsync<Exception>(() => generator.GenerateAsync(["chunk"]));

        // Interactive callers keep the lexical-fallback shape: the veto stays wrapped in IOException.
        AssertEx.Equal(typed ? typeof(OperatorEjectedException) : typeof(IOException), failure.GetType());
        AssertEx.Equal(1, supervisor.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILlamaServerProcessSupervisor.EnsureRunningAsync)));
        AssertEx.Empty(supervisor.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ILlamaServerProcessSupervisor.TryAcquireInferenceLease)));
    }

    [Test]
    [Arguments(ModelResidencyIntent.Background)]
    [Arguments(ModelResidencyIntent.Transient)]
    public async Task GenerateAsync_NonInteractiveBatchesKeepTheirIntentOnEveryLease(ModelResidencyIntent intent)
    {
        using var server = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        var supervisor = MarkedSupervisor(server.BaseAddress, blocked: false);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(30), intent);

        _ = await generator.GenerateAsync(["first"]);
        _ = await generator.GenerateAsync(["second"]);

        _ = supervisor.Received(2).TryAcquireInferenceLease(EmbedModel, ModelRole.Embedding, intent);
        _ = supervisor.DidNotReceive().TryAcquireInferenceLease(EmbedModel, ModelRole.Embedding);
    }

    [Test]
    [Arguments(ModelResidencyIntent.Background, true, true)]
    [Arguments(ModelResidencyIntent.Background, false, false)]
    [Arguments(ModelResidencyIntent.Interactive, true, false)]
    public async Task GenerateAsync_WhenTheLeaseIsRefusedForAnEvictingProcessBehindACachedAdapter_TypesItOnlyUnderTheMark(ModelResidencyIntent intent,
        bool blocked,
        bool typed)
    {
        // Unmarked is an image-job drain: it keeps today's IOException, like an Interactive caller under the mark.
        using var server = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = MarkedSupervisor(server.BaseAddress, blocked);
        supervisor.TryAcquireInferenceLease(EmbedModel, ModelRole.Embedding)
                  .Returns(LlamaServerLeaseAcquisition.Granted(lease), LlamaServerLeaseAcquisition.Evicting);
        supervisor.TryAcquireInferenceLease(EmbedModel, ModelRole.Embedding, intent)
                  .Returns(LlamaServerLeaseAcquisition.Granted(lease), LlamaServerLeaseAcquisition.Evicting);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(30), intent);
        _ = await generator.GenerateAsync(["chunk"]);

        var failure = await AssertEx.ThrowsAsync<Exception>(() => generator.GenerateAsync(["chunk"]));

        AssertEx.Equal(typed ? typeof(OperatorEjectedException) : typeof(IOException), failure.GetType());
        AssertEx.Equal(1, supervisor.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILlamaServerProcessSupervisor.EnsureRunningAsync)),
            "The refusal must not re-ensure (or relaunch) the cached adapter.");
        AssertEx.Equal(1, server.RequestCount, "The refused request must never reach the server.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GenerateAsync_WhenABackgroundBatchFindsTheServerGone_TypesItOnlyUnderTheMark(bool blocked)
    {
        var gone = StubServer.Returning(HttpStatusCode.OK, EmbeddingResponseWith("[0.25,-0.5,0.75]"));
        using var lease = new RecordingInferenceLease();
        var supervisor = MarkedSupervisor(gone.BaseAddress, blocked, lease);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(30), ModelResidencyIntent.Background);
        _ = await generator.GenerateAsync(["chunk"]);
        gone.Dispose();

        var failure = await AssertEx.ThrowsAsync<Exception>(() => generator.GenerateAsync(["chunk"]));

        // Unmarked keeps today's transport failure so the chunk embedder's own one-retry budget still applies.
        AssertEx.Equal(blocked ? typeof(OperatorEjectedException) : typeof(HttpRequestException), failure.GetType());
        if (blocked)
        {
            AssertEx.True(failure.InnerException is HttpRequestException, "The original failure must be the veto's cause.");
        }

        await supervisor.Received(1).WaitForProcessExitAsync(EmbedModel, ModelRole.Embedding, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        AssertEx.Equal(1, supervisor.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILlamaServerProcessSupervisor.EnsureRunningAsync)));
    }

    [Test]
    public async Task GenerateAsync_WhenTheServerAnswersNon2xxUnderTheMark_StaysARejectionWithoutAskingTheMark()
    {
        using var server = StubServer.Returning(HttpStatusCode.InternalServerError, OversizedInputBody);
        var supervisor = MarkedSupervisor(server.BaseAddress, blocked: true);
        using var generator = new DeferredLlamaServerEmbeddingGenerator(supervisor, EmbedModel, TimeSpan.FromSeconds(30), ModelResidencyIntent.Background);

        var failure = await AssertEx.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(["chunk"]));

        AssertEx.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        _ = supervisor.DidNotReceiveWithAnyArgs().IsBackgroundLaunchBlocked(default!, default);
    }

    // A supervisor whose ensure hands out the endpoint, whose lease is granted (without an endpoint, so the ensured one stands), and whose
    // operator eject mark is set or clear.
    private static ILlamaServerProcessSupervisor MarkedSupervisor(Uri endpoint, bool blocked, ILlamaServerInferenceLease? lease = null)
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        var resolved = new LlamaServerEndpoint
        {
            ModelName = EmbedModel,
            Role = ModelRole.Embedding,
            BaseAddress = endpoint
        };
        supervisor.EnsureRunningAsync(EmbedModel, ModelRole.Embedding, Arg.Any<CancellationToken>()).Returns(resolved);
        supervisor.EnsureRunningAsync(EmbedModel, ModelRole.Embedding, Arg.Any<ModelResidencyIntent>(), Arg.Any<CancellationToken>()).Returns(resolved);
        var granted = LlamaServerLeaseAcquisition.Granted(lease ?? Substitute.For<ILlamaServerInferenceLease>());
        supervisor.TryAcquireInferenceLease(EmbedModel, ModelRole.Embedding).Returns(granted);
        supervisor.TryAcquireInferenceLease(EmbedModel, ModelRole.Embedding, Arg.Any<ModelResidencyIntent>()).Returns(granted);
        supervisor.WaitForProcessExitAsync(EmbedModel, ModelRole.Embedding, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        supervisor.IsBackgroundLaunchBlocked(EmbedModel, ModelRole.Embedding).Returns(blocked);
        return supervisor;
    }

    private static FakeProcessSupervisor SupervisorFor(StubServer server)
    {
        return new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress
        };
    }

    /// <summary>
    ///     A single-shot loopback HTTP server that answers every request with one fixed status + JSON body. Binds an
    ///     ephemeral port so parallel tests never collide.
    /// </summary>
    private sealed class StubServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        private StubServer(HttpListener listener, Uri baseAddress)
        {
            _listener = listener;
            BaseAddress = baseAddress;
        }

        public Uri BaseAddress { get; }

        private int _requestCount;

        /// <summary>How many requests reached this server: the batch-send witness.</summary>
        public int RequestCount => Volatile.Read(ref _requestCount);

        public static StubServer Returning(HttpStatusCode status, string body)
        {
            // Probe for a free ephemeral port: HttpListener has no "bind port 0" mode, so ask the OS for one via a
            // throwaway TcpListener and reuse the number. A racing bind is possible in principle but the window is
            // sub-millisecond and the alternative (a fixed port) collides with parallel test classes deterministically.
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, port: 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            var server = new StubServer(listener, new Uri($"http://127.0.0.1:{port}/v1"));
            server.Serve(status, body);
            return server;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Close();
            _cts.Dispose();
        }

        private void Serve(HttpStatusCode status, string body)
        {
            _ = Task.Run(async () =>
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        HttpListenerContext context;
                        try
                        {
                            context = await _listener.GetContextAsync();
                        }
                        catch (HttpListenerException)
                        {
                            return; // Disposed.
                        }
                        catch (ObjectDisposedException)
                        {
                            return;
                        }

                        _ = Interlocked.Increment(ref _requestCount);
                        var payload = Encoding.UTF8.GetBytes(body);
                        context.Response.StatusCode = (int)status;
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = payload.Length;
                        await context.Response.OutputStream.WriteAsync(payload, _cts.Token);
                        context.Response.Close();
                    }
                },
                _cts.Token);
        }
    }
}
