namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Text.Json;
using Microsoft.Extensions.AI;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A <see cref="DeferredLlamaServerChatClient" /> sends to the endpoint on the granted lease, not the address its ensure returned: the two
///     steps are not atomic, and by the grant the ensured port may serve another model.
/// </summary>
/// <remarks>
///     The ordinary switch: the model is ejected after the ensure, another model takes its port, and the model respawns on another one. Over
///     real loopback servers, because what is pinned is which server receives the prompt.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class DeferredLlamaServerGrantedEndpointTests
{
    private const string CompletionBody =
        "{\"id\":\"c\",\"object\":\"chat.completion\",\"created\":0,\"model\":\"model-a\","
        + "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],"
        + "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";

    private const string StreamingBody =
        "data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"model-a\","
        + "\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":null}]}\n\n"
        + "data: {\"id\":\"c\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"model-a\","
        + "\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n"
        + "data: [DONE]\n\n";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WhenTheModelMovesBetweenEnsureAndGrant_SendsToTheGrantedEndpointWithItsSlots(bool streaming)
    {
        var contentType = streaming ? "text/event-stream" : "application/json";
        using var ensured = CapturingServer.Start(streaming ? StreamingBody : CompletionBody, contentType);
        using var granted = CapturingServer.Start(streaming ? StreamingBody : CompletionBody, contentType);
        using var lease = new RecordingInferenceLease();
        var scheduler = new RecordingCalibrationScheduler();
        var supervisor = new FakeProcessSupervisor
        {
            // The ensured process ran one slot; the granted one runs two, so the background pin witnesses whose slots were read.
            EnsureEndpoint = ensured.BaseAddress,
            EnsureParallelSlots = 1,
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease, new LlamaServerEndpoint
            {
                ModelName = "model-a",
                Role = ModelRole.Chat,
                BaseAddress = granted.BaseAddress,
                ParallelSlots = LlamaServerChatSlots.Count
            })
        };
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(30), scheduler,
            residencyIntent: ModelResidencyIntent.Background);

        await SendAsync(client, streaming);

        AssertEx.Null(ensured.CapturedBody, "The prompt must not reach the model now on the ensured port.");
        using var body = JsonDocument.Parse(AssertEx.NotNull(granted.CapturedBody, "The prompt must reach the granted endpoint."));
        AssertEx.Equal(LlamaServerChatSlots.Background, body.RootElement.GetProperty("id_slot").GetInt32());
        AssertEx.ContainsSingle(scheduler.Addresses, address => address == granted.BaseAddress, "Calibration must target the granted endpoint.");
        AssertEx.Equal(expected: 1, scheduler.Scheduled);
        AssertEx.True(lease.Disposed, "The request-lifetime lease must be released when the request ends.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WhenNoGrantFollowsTheEnsure_ReEnsuresBoundedThenFailsRetryablyWithoutSending(bool streaming)
    {
        using var server = CapturingServer.Start(streaming ? StreamingBody : CompletionBody, streaming ? "text/event-stream" : "application/json");
        var scheduler = new RecordingCalibrationScheduler();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.NotRunning
        };
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(30), scheduler);

        var failure = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => SendAsync(client, streaming));

        AssertEx.Contains(failure.Message, "temporarily unavailable", StringComparison.Ordinal);
        AssertEx.Equal(expected: 4, supervisor.EnsureCalls, "One ensure plus the model proxy's three re-ensures.");
        AssertEx.Null(server.CapturedBody, "No prompt may go out without a lease on a supervised key.");
        AssertEx.Equal(expected: 0, scheduler.Scheduled);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WhenSchedulingThrows_ReleasesTheLeaseBeforeSending(bool streaming)
    {
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = new Uri("http://127.0.0.1:9/v1"),
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease)
        };
        var scheduler = Substitute.For<ITokenEstimatorCalibrationScheduler>();
        scheduler.When(s => s.Schedule("model-a", Arg.Any<Uri>())).Do(_ => throw new InvalidOperationException("schedule"));
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(5), scheduler);

        var failure = await AssertEx.ThrowsAsync<InvalidOperationException>(() => SendAsync(client, streaming));

        AssertEx.Equal("schedule", failure.Message);
        AssertEx.True(lease.Disposed);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ActiveStream_RetiresItsAdapterOnlyAfterTheLastRequestExits(bool rebind)
    {
        var old = new Uri("http://127.0.0.1:8081/v1");
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = old
        };
        var first = Substitute.For<IChatClient>();
        first.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
             .Returns(_ => Updates());
        var second = Substitute.For<IChatClient>();
        second.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
              .Returns(new ChatResponse(new ChatMessage(ChatRole.Assistant, "replacement")));
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(30),
            clientFactory: address => address == old ? first : second);
        ChatMessage[] messages = [new(ChatRole.User, "hi")];

        await using (var stream = client.GetStreamingResponseAsync(messages).GetAsyncEnumerator())
        {
            AssertEx.True(await stream.MoveNextAsync());
            await using (var another = client.GetStreamingResponseAsync(messages).GetAsyncEnumerator())
            {
                AssertEx.True(await another.MoveNextAsync());
                if (rebind)
                {
                    supervisor.EnsureEndpoint = new Uri("http://127.0.0.1:8082/v1");
                    await SendAsync(client, streaming: false);
                }
                else
                {
                    client.Dispose();
                }

                first.DidNotReceive().Dispose();
            }

            first.DidNotReceive().Dispose();
            AssertEx.True(await stream.MoveNextAsync());
        }

        first.Received(1).Dispose();

        static async IAsyncEnumerable<ChatResponseUpdate> Updates()
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "first");
            yield return new ChatResponseUpdate(ChatRole.Assistant, "second");
        }
    }

    [Test]
    public async Task WhenAnOldEndpointFailsLate_KeepsTheNewBindingAndCalibration()
    {
        using var server = CapturingServer.Start(CompletionBody, "application/json");
        var old = new Uri("http://127.0.0.1:9/v1");
        using var first = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress
        };
        supervisor.EnsureEndpointSequence.Enqueue(old);
        supervisor.LeaseSequence.Enqueue(LlamaServerLeaseAcquisition.Granted(first));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(initialState: false);
        var scheduler = Substitute.For<ITokenEstimatorCalibrationScheduler>();
        scheduler.When(s => s.Schedule("model-a", old)).Do(_ =>
        {
            entered.SetResult();
            if (!release.Wait(TestBudgets.Contended))
            {
                throw new TimeoutException();
            }

            throw new HttpRequestException(HttpRequestError.ConnectionError);
        });
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(30), scheduler);

        var late = Task.Run(async () => await SendAsync(client, streaming: false));
        try
        {
            await entered.Task.WaitAsync(TestBudgets.Contended);
            await SendAsync(client, streaming: false);
        }
        finally
        {
            release.Set();
            await late;
        }

        AssertEx.True(first.Disposed);
        AssertEx.Equal(3, supervisor.EnsureCalls);
        scheduler.Received(1).Invalidate("model-a");
    }

    [Test]
    public async Task WhenAStreamIsAbandoned_ReleasesTheLeaseAndClearsTheBindingOnDisposal()
    {
        using var server = CapturingServer.Start(StreamingBody, "text/event-stream");
        using var lease = new RecordingInferenceLease();
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.Granted(lease)
        };
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(30));
        await using (var updates = client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).GetAsyncEnumerator())
        {
            AssertEx.True(await updates.MoveNextAsync());
            AssertEx.False(lease.Disposed);
            AssertEx.NotNull((client.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata)?.ProviderUri);
        }

        AssertEx.True(lease.Disposed);
        client.Dispose();
        AssertEx.Null((client.GetService(typeof(ChatClientMetadata)) as ChatClientMetadata)?.ProviderUri);
        await AssertEx.ThrowsAsync<ObjectDisposedException>(() => SendAsync(client, streaming: true));
    }

    [Test]
    public async Task OnAConfiguredExternalAttachment_SendsLeaseless()
    {
        using var server = CapturingServer.Start(CompletionBody, "application/json");
        var supervisor = new FakeProcessSupervisor
        {
            EnsureEndpoint = server.BaseAddress,
            LeaseAcquisition = LlamaServerLeaseAcquisition.NotRunning,
            ExternallyAttached = true
        };
        using var client = new DeferredLlamaServerChatClient(supervisor, "model-a", TimeSpan.FromSeconds(30));

        await SendAsync(client, streaming: false);

        AssertEx.NotNull(server.CapturedBody, "An external attachment has no process to lease and is sent to as configured.");
        AssertEx.Equal(expected: 1, supervisor.EnsureCalls);
    }

    private static async Task SendAsync(DeferredLlamaServerChatClient client, bool streaming)
    {
        if (!streaming)
        {
            _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None);
            return;
        }

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None))
        {
            // Drained so the request is sent.
        }
    }

    private sealed class RecordingCalibrationScheduler : ITokenEstimatorCalibrationScheduler
    {
        public int Scheduled => Addresses.Count;

        public List<Uri> Addresses { get; } = [];

        public void Schedule(string modelName, Uri llamaServerBaseAddress)
        {
            Addresses.Add(llamaServerBaseAddress);
        }

        public void Invalidate(string modelName)
        {
        }
    }
}
