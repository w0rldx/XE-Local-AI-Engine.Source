namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Text.Json;
using Microsoft.Extensions.AI;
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
