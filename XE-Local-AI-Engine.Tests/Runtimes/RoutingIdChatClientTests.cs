namespace XE_Local_AI_Engine.Tests.Runtimes;

using Microsoft.Extensions.AI;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class RoutingIdChatClientTests
{
    private const string RoutingId = "rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M";
    private const string WireId = "unsloth/Qwen3.5-9B-GGUF:Q4_K_M";

    [Test]
    public async Task GetResponseAsync_SendsTheWireIdOnAClone_AndReportsTheRoutingId()
    {
        var inner = Substitute.For<IChatClient>();
        ChatOptions? seen = null;
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 seen = call.Arg<ChatOptions?>();
                 return new ChatResponse(new ChatMessage(ChatRole.Assistant, "hi"))
                 {
                     ModelId = WireId
                 };
             });
        var callerOptions = new ChatOptions
        {
            ModelId = RoutingId,
            Temperature = 0.25f
        };
        using var client = new RoutingIdChatClient(inner, RoutingId, WireId);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], callerOptions);

        var sent = AssertEx.NotNull(seen);
        AssertEx.Equal(WireId, sent.ModelId);
        AssertEx.Equal(0.25f, sent.Temperature);
        AssertEx.False(ReferenceEquals(callerOptions, sent), "The inner client must receive a clone, never the caller's options.");
        AssertEx.Equal(RoutingId, callerOptions.ModelId);
        AssertEx.Equal(RoutingId, response.ModelId);
    }

    [Test]
    public async Task GetResponseAsync_WithoutCallerOptions_SendsTheWireId()
    {
        var inner = Substitute.For<IChatClient>();
        ChatOptions? seen = null;
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 seen = call.Arg<ChatOptions?>();
                 return new ChatResponse(new ChatMessage(ChatRole.Assistant, "hi"));
             });
        using var client = new RoutingIdChatClient(inner, RoutingId, WireId);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]);

        AssertEx.Equal(WireId, AssertEx.NotNull(seen).ModelId);
        AssertEx.Equal(RoutingId, response.ModelId);
    }

    [Test]
    public async Task GetStreamingResponseAsync_SendsTheWireIdOnAClone_AndEveryUpdateCarriesTheRoutingId()
    {
        var inner = Substitute.For<IChatClient>();
        ChatOptions? seen = null;
        inner.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 seen = call.Arg<ChatOptions?>();
                 return Updates(new ChatResponseUpdate(ChatRole.Assistant, "a")
                     {
                         ModelId = WireId
                     },
                     new ChatResponseUpdate(ChatRole.Assistant, "b")
                     {
                         ModelId = WireId
                     },
                     new ChatResponseUpdate
                     {
                         Contents =
                         [
                             new UsageContent(new UsageDetails
                             {
                                 TotalTokenCount = 3
                             })
                         ]
                     });
             });
        var callerOptions = new ChatOptions
        {
            ModelId = RoutingId
        };
        using var client = new RoutingIdChatClient(inner, RoutingId, WireId);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], callerOptions))
        {
            updates.Add(update);
        }

        var sent = AssertEx.NotNull(seen);
        AssertEx.Equal(WireId, sent.ModelId);
        AssertEx.False(ReferenceEquals(callerOptions, sent), "The inner client must receive a clone, never the caller's options.");
        AssertEx.Equal(RoutingId, callerOptions.ModelId);
        AssertEx.Equal(3, updates.Count);
        AssertEx.True(updates.All(static update => update.ModelId == RoutingId),
            "Every stream update must carry the routing id: " + string.Join(", ", updates.Select(static update => update.ModelId ?? "<null>")));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Updates(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }
}
