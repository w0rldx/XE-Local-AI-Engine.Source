namespace XE_Local_AI_Engine.Tests.Providers.OpenAICompat;

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The engine-managed model's chat client over a recording transport: its leases, its image guard and the declarations it reads
///     per send. Assertions are on the serialized request that left the process.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ManagedSocketChatClientTests
{
    private static readonly Uri PlaceholderBase = new("http://xe-vllm.invalid/v1/");

    [Test]
    public async Task Send_HoldsARequestLeaseForTheSendOnly_AndInATurnUsesTheTurnsLease()
    {
        var recorder = new OpenAiWireRecorder();
        var endpoint = new SpyManagedExternalEndpoint
        {
            Generation = 7
        };
        using var client = Client(endpoint, recorder, _ => ManagedExternalTestData.Model());

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None);
        AssertEx.Equal(1, endpoint.Acquires);
        AssertEx.Equal(0, endpoint.Held);

        await using var turnLease = await endpoint.AcquireAsync(ManagedExternalTestData.WireId, CancellationToken.None);
        await using (ManagedExternalLeaseScope.Begin(ManagedExternalTestData.ModelId, turnLease))
        {
            _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None);
        }

        // The turn's own acquire plus the direct send's: the in-turn send took none of its own.
        AssertEx.Equal(2, endpoint.Acquires);
        AssertEx.Equal(2, recorder.Requests.Count);
        AssertEx.False(recorder.LastRequest.HasAuthorizationHeader, "the managed server is keyless.");
    }

    /// <summary>The managed server would fetch an image link itself: it is refused before a lease or a byte goes out, while a data: image still sends.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Send_WithAnImageByLink_IsRefusedBeforeLeasingOrSending(bool streaming)
    {
        var recorder = new OpenAiWireRecorder
        {
            Responder = _ => streaming ? OpenAiWireRecorder.Stream("{\"content\":\"ok\"}") : OpenAiWireRecorder.Completion("ok")
        };
        var endpoint = new SpyManagedExternalEndpoint();
        using var client = Client(endpoint, recorder, _ => ManagedExternalTestData.Model());
        ChatMessage[] linked = [new(ChatRole.User, [new TextContent("what is this?"), new UriContent(new Uri("https://example.com/cat.png"), "image/png")])];

        _ = await AssertEx.ThrowsAsync<ExternalProviderRequestRejectedException>(() => streaming
            ? client.GetStreamingResponseAsync(linked, options: null, CancellationToken.None).ToChatResponseAsync(CancellationToken.None)
            : client.GetResponseAsync(linked, options: null, CancellationToken.None));

        AssertEx.Empty(recorder.Requests);
        AssertEx.Equal(0, endpoint.Acquires);

        ChatMessage[] attached =
        [
            new(ChatRole.User, [
                new TextContent("what is this?"), new DataContent(new byte[]
                {
                    0x89,
                    0x50,
                    0x4E,
                    0x47
                }, "image/png")
            ])
        ];
        if (streaming)
        {
            _ = await client.GetStreamingResponseAsync(attached, options: null, CancellationToken.None).ToChatResponseAsync(CancellationToken.None);
        }
        else
        {
            _ = await client.GetResponseAsync(attached, options: null, CancellationToken.None);
        }

        AssertEx.Contains(AssertEx.NotNull(recorder.LastRequest.Body), "data:image/png;base64,");
    }

    /// <summary>
    ///     The declarations are read on every send while its lease is held, never at construction: a model whose thinking switch is
    ///     declared after the client was built gets the switch on its next send.
    /// </summary>
    [Test]
    public async Task TheDeclarations_AreReadPerSend_WhileTheLeaseIsHeld()
    {
        var recorder = new OpenAiWireRecorder();
        var endpoint = new SpyManagedExternalEndpoint();
        var declared = ManagedExternalTestData.Model();
        var heldAtRead = new List<int>();
        using var client = Client(endpoint, recorder, _ =>
        {
            heldAtRead.Add(endpoint.Held);
            return declared;
        });

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None);
        declared = declared with
        {
            ThinkingSwitch = true
        };
        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None);

        AssertEx.Equal("1,1", string.Join(',', heldAtRead), "Each send read its declarations once, with its own lease held.");
        using var first = JsonDocument.Parse(AssertEx.NotNull(recorder.Requests[0].Body));
        using var second = JsonDocument.Parse(AssertEx.NotNull(recorder.Requests[1].Body));
        AssertEx.False(first.RootElement.TryGetProperty("chat_template_kwargs", out _), "The first send declared no thinking switch.");
        AssertEx.False(second.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    /// <summary>A caller's routing id never reaches the server: the wire id goes on a clone, and the caller's options keep their id.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Send_SendsTheWireId_AndLeavesTheCallerOptionsUntouched(bool streaming)
    {
        var recorder = new OpenAiWireRecorder
        {
            Responder = _ => streaming ? OpenAiWireRecorder.Stream("{\"content\":\"ok\"}") : OpenAiWireRecorder.Completion("ok")
        };
        using var client = Client(new SpyManagedExternalEndpoint(), recorder, _ => ManagedExternalTestData.Model());
        var options = new ChatOptions
        {
            ModelId = "rt:vllm/" + ManagedExternalTestData.WireId
        };

        if (streaming)
        {
            _ = await client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None).ToChatResponseAsync(CancellationToken.None);
        }
        else
        {
            _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None);
        }

        using var body = JsonDocument.Parse(AssertEx.NotNull(recorder.LastRequest.Body));
        AssertEx.Equal(ManagedExternalTestData.WireId, body.RootElement.GetProperty("model").GetString());
        AssertEx.Equal("rt:vllm/" + ManagedExternalTestData.WireId, options.ModelId);
    }

    /// <summary>
    ///     vLLM ends a request its stopped server aborted with finish_reason "abort", which the SDK cannot parse: the send fails as a stopped
    ///     server, after the text already streamed, and gives its lease back.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AnAbortedRequest_FailsAsAStoppedServer_AfterTheStreamedText(bool streaming)
    {
        var recorder = new OpenAiWireRecorder
        {
            Responder = _ => streaming ? OpenAiWireRecorder.Stream("{\"content\":\"partial\"}", "{},\"finish_reason\":\"abort\"") : AbortedCompletion()
        };
        var endpoint = new SpyManagedExternalEndpoint();
        using var client = Client(endpoint, recorder, _ => ManagedExternalTestData.Model());
        var streamed = new StringBuilder();

        var failure = await AssertEx.ThrowsAsync<ManagedModelStoppedException>(async () =>
        {
            if (!streaming)
            {
                _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None);
                return;
            }

            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options: null, CancellationToken.None))
            {
                _ = streamed.Append(update.Text);
            }
        });

        AssertEx.Contains(failure.Message, "server was stopped");
        AssertEx.Equal(streaming ? "partial" : string.Empty, streamed.ToString());
        AssertEx.Equal(0, endpoint.Held, "The failed send kept its lease.");
    }

    private static HttpResponseMessage AbortedCompletion() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"c\",\"object\":\"chat.completion\",\"created\":0,\"model\":\"m\",\"choices\":[{\"index\":0,"
                                        + "\"message\":{\"role\":\"assistant\",\"content\":\"partial\"},\"finish_reason\":\"abort\"}]}", Encoding.UTF8, "application/json")
        };

    private static ManagedSocketChatClient Client(SpyManagedExternalEndpoint endpoint,
        OpenAiWireRecorder recorder,
        Func<CancellationToken, ExternalProviderModelDescriptor> model) =>
        new(endpoint, ManagedExternalTestData.ModelId, ManagedExternalTestData.WireId, ct => ValueTask.FromResult(model(ct)), PlaceholderBase,
            TimeSpan.FromMinutes(1), recorder.CreateHandler);
}
