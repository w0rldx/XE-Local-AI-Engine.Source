namespace XE_Local_AI_Engine.Tests.Chat;

using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client;
using XE_Local_AI_Engine.Client.Configuration;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Integration)]
public sealed class NodeChatHubTests
{
    [Test]
    public async Task Negotiate_WhenTokenMissing_ReturnsUnauthorized()
    {
        await using var factory = new TestServerWebAppFactory();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/local/v1/chat/hub/negotiate?negotiateVersion=1")
        {
            Content = new StringContent(string.Empty)
        };
        request.Headers.Add("Origin", "http://localhost");

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Test]
    public async Task Negotiate_WhenOriginIsUnsafe_ReturnsForbidden()
    {
        await using var factory = new TestServerWebAppFactory();
        using var client = factory.CreateClient();

        using var request = CreateNegotiateRequest(factory);
        request.Headers.Remove("Origin");
        request.Headers.Add("Origin", "https://evil.example");

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Test]
    public async Task SendMessage_WhenAuthorized_StreamsEventsInOrder()
    {
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var requestId = Guid.NewGuid();

        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddScoped<INodeChatStreamService, DeterministicNodeChatStreamService>();
            }
        };
        await using var connection = new HubConnectionBuilder()
                                     .WithUrl("http://localhost" + LocalApiRoutes.LocalChat.Hub, options =>
                                     {
                                         options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                                         options.AccessTokenProvider = () => Task.FromResult<string?>(factory.CreateNodeAccessToken());
                                         options.Headers.Add("Origin", "http://localhost");
                                     })
                                     .WithNodeJsonProtocol()
                                     .Build();

        await connection.StartAsync();

        var events = new List<ChatStreamEvent>();
        await foreach (var streamEvent in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                           new NodeChatStreamRequest(conversationId, "hello", MessageId: messageId, RequestId: requestId)))
        {
            events.Add(streamEvent);
        }

        AssertEx.Equal(expected: 3, events.Count);
        AssertEx.Equal(ChatStreamEventTypes.AssistantStreaming, events[0].Type);
        AssertEx.Equal(ChatStreamEventTypes.AssistantDelta, events[1].Type);
        AssertEx.Equal(ChatStreamEventTypes.AssistantCompleted, events[2].Type);
        AssertEx.True(events.All(streamEvent => streamEvent.ConversationId == conversationId));
        AssertEx.True(events.All(streamEvent => streamEvent.MessageId == messageId));
        AssertEx.True(events.All(streamEvent => streamEvent.RequestId == requestId));
    }

    [Test]
    public async Task RegenerateMessage_CarriesTheWebReviewModeThenTheKnowledgeCollectionAfterSamplingOptions()
    {
        // Positional over the wire: autoAcceptWebContent, then knowledgeCollectionId, are appended AFTER samplingOptions,
        // and the order is the contract.
        var regeneration = Substitute.For<INodeChatRegenerationService>();
        regeneration.RegenerateAsync(Arg.Any<Guid>(),
                        Arg.Any<Guid>(),
                        Arg.Any<string?>(),
                        Arg.Any<bool>(),
                        Arg.Any<bool>(),
                        Arg.Any<IReadOnlyDictionary<Guid, Guid>?>(),
                        Arg.Any<SamplingOptions?>(),
                        Arg.Any<bool>(),
                        Arg.Any<string?>(),
                        Arg.Any<IReadOnlyList<Guid>?>(),
                        Arg.Any<CancellationToken>())
                    .Returns(AsyncEnumerable.Empty<ChatStreamEvent>());
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatRegenerationService>();
                services.AddSingleton(regeneration);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        _ = await connection.StreamAsync<ChatStreamEvent>("RegenerateMessage",
                                conversationId,
                                messageId,
                                null,
                                true,
                                false,
                                null,
                                null,
                                true,
                                "PROJECT-A")
                            .ToListAsync();

        _ = regeneration.Received(1)
                        .RegenerateAsync(conversationId,
                            messageId,
                            null,
                            true,
                            false,
                            null,
                            null,
                            true,
                            "PROJECT-A",
                            null,
                            Arg.Any<CancellationToken>());

        Guid[] files = [Guid.NewGuid(), Guid.NewGuid()];
        _ = await connection.StreamAsync<ChatStreamEvent>("RegenerateMessageWithAttachments",
                                conversationId,
                                messageId,
                                null,
                                true,
                                false,
                                null,
                                null,
                                true,
                                "PROJECT-A",
                                files)
                            .ToListAsync();

        _ = regeneration.Received(1)
                        .RegenerateAsync(conversationId,
                            messageId,
                            null,
                            true,
                            false,
                            null,
                            null,
                            true,
                            "PROJECT-A",
                            Arg.Is<IReadOnlyList<Guid>?>(ids => ids != null && ids.SequenceEqual(files)),
                            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RegenerateMessage_WithoutTheKnowledgeCollectionArgument_IsRejectedByTheHubProtocol()
    {
        // SignalR binds hub arguments by position and count, so a client sending the pre-collection eight arguments fails.
        await using var factory = new TestServerWebAppFactory();
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        _ = await AssertEx.ThrowsAsync<HubException>(async () =>
            _ = await connection.StreamAsync<ChatStreamEvent>("RegenerateMessage", Guid.NewGuid(), Guid.NewGuid(), null, true, false, null, null, false)
                                .ToListAsync());
    }

    [Test]
    public async Task SendMessage_WithAnInvalidKnowledgeCollection_IsRefusedWithTheSentence()
    {
        // The collection is the knowledge isolation boundary, so a malformed id is refused before anything runs rather than
        // silently searching DEFAULT; the real service throws eagerly and the hub forwards the sentence.
        await using var factory = new TestServerWebAppFactory();
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        var exception = await AssertEx.ThrowsAsync<HubException>(async () =>
            _ = await connection.StreamAsync<ChatStreamEvent>("SendMessage",
                                    new NodeChatStreamRequest(Guid.NewGuid(), "hi", UseKnowledgeBase: true, KnowledgeCollectionId: "../other"))
                                .ToListAsync());

        AssertEx.Contains(exception.Message, "The knowledge collection id is invalid.");
    }

    [Test]
    public async Task SendMessage_WhenContentExceedsTheCap_FailsLegiblyAndNeverReachesTheStreamService()
    {
        // The three halves of the message-size defect, pinned end to end over a real SignalR connection:
        // the send is rejected AT THE HUB (so nothing is persisted and the conversation cannot be poisoned), the client
        // receives a message naming both sizes instead of the generic "local-chat-stream-failed" stream failure, and the
        // rejection happens below the transport's own MaximumReceiveMessageSize so the connection survives it.
        var recorder = new RecordingNodeChatStreamService();
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddSingleton<INodeChatStreamService>(recorder);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        // One byte past the shipped 256 KB default, and still well under the 512 KB transport ceiling.
        var oversized = new string(c: 'a', count: (256 * 1024) + 1);

        var exception = await AssertEx.ThrowsAsync<HubException>(async () =>
        {
            await foreach (var _ in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                               new NodeChatStreamRequest(Guid.NewGuid(), oversized)))
            {
                // The stream must fault before it yields anything.
            }
        });

        AssertEx.Contains(exception.Message, "Your message is too large");
        AssertEx.Contains(exception.Message, "257 KiB");
        AssertEx.Contains(exception.Message, "limit 256 KiB");
        AssertEx.Contains(exception.Message, "Attach large documents as files instead.");
        AssertEx.False(recorder.Invoked, "an over-cap send must be rejected before the stream service persists the user turn");
        AssertEx.False(exception.Message.Contains("aaaa", StringComparison.Ordinal), "the rejection must not echo the message content");
    }

    /// <summary>
    ///     <c>ExecutionParent</c> is server-set: an engine stamps it on the requests it builds, and a client-supplied one
    ///     would forge a link from its own turn's run envelope to an engine journal.
    /// </summary>
    [Test]
    public async Task SendMessage_WhenAClientNamesAnExecutionParent_ClearsItBeforeTheStreamService()
    {
        var recorder = new RecordingNodeChatStreamService();
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddSingleton<INodeChatStreamService>(recorder);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        await foreach (var _ in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                           new NodeChatStreamRequest(Guid.NewGuid(),
                               "hello",
                               ExecutionParent: new ExecutionParent
                               {
                                   Kind = ExecutionParentKinds.WorkSessionStep,
                                   Id = Guid.NewGuid()
                               })))
        {
            // The scrub is what this pins; the stream itself is the recorder's fixed single event.
        }

        AssertEx.True(recorder.Invoked, "the send itself is not rejected — only the field is dropped.");
        AssertEx.Null(AssertEx.NotNull(recorder.LastRequest).ExecutionParent, "a client may not link its own turn to an engine execution.");
    }

    [Test]
    public async Task SendMessage_WhenTheOperatorLowersTheCap_RejectsAtTheConfiguredLimit()
    {
        var recorder = new RecordingNodeChatStreamService();
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddSingleton<INodeChatStreamService>(recorder);
                services.Configure<SecurityOptions>(options => options.MaxMessageSizeKb = 1);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        var exception = await AssertEx.ThrowsAsync<HubException>(async () =>
        {
            await foreach (var _ in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                               new NodeChatStreamRequest(Guid.NewGuid(), new string(c: 'a', count: 1025))))
            {
                // The stream must fault before it yields anything.
            }
        });

        AssertEx.Contains(exception.Message, "limit 1 KiB");
        AssertEx.False(recorder.Invoked);
    }

    [Test]
    public async Task SendMessage_WhenTheOperatorRaisesTheCapAboveTheOldTransportCeiling_StillRejectsLegibly()
    {
        // 700 KB passes the validator. With a fixed 512 KB transport ceiling the paste tripped SignalR's frame-size error
        // first, which closes the whole connection; the ceiling now follows the cap, so the app-level refusal wins.
        var recorder = new RecordingNodeChatStreamService();
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddSingleton<INodeChatStreamService>(recorder);
                services.Configure<SecurityOptions>(options => options.MaxMessageSizeKb = 700);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        var exception = await AssertEx.ThrowsAsync<HubException>(async () =>
        {
            await foreach (var _ in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                               new NodeChatStreamRequest(Guid.NewGuid(), new string(c: 'a', count: 701 * 1024))))
            {
                // The stream must fault before it yields anything.
            }
        });

        AssertEx.Contains(exception.Message, "limit 700 KiB");
        AssertEx.Equal(HubConnectionState.Connected, connection.State, "the refusal ends one stream, not the connection.");
        AssertEx.False(recorder.Invoked);
    }

    [Test]
    public async Task SendMessage_WhenContentIsExactlyAtTheCap_IsAccepted()
    {
        var recorder = new RecordingNodeChatStreamService();
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddSingleton<INodeChatStreamService>(recorder);
                services.Configure<SecurityOptions>(options => options.MaxMessageSizeKb = 1);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        await foreach (var _ in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                           new NodeChatStreamRequest(Guid.NewGuid(), new string(c: 'a', count: 1024))))
        {
            // Drained; the assertion below is that the send reached the service at all.
        }

        AssertEx.True(recorder.Invoked, "a message exactly at the cap must reach the stream service");
    }

    [Test]
    public async Task SendMessage_AtARaisedCapMadeOfEscapedCharacters_StillFitsTheTransport()
    {
        // Every backslash doubles on the wire, so a paste exactly at a 700 KB cap is a ~1.4 MB frame: the derived ceiling must
        // carry that escaping headroom, or the transport closes the connection on a message the cap itself allows.
        var recorder = new RecordingNodeChatStreamService();
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<INodeChatStreamService>();
                services.AddSingleton<INodeChatStreamService>(recorder);
                services.Configure<SecurityOptions>(options => options.MaxMessageSizeKb = 700);
            }
        };
        await using var connection = CreateHubConnection(factory);
        await connection.StartAsync();

        await foreach (var _ in connection.StreamAsync<ChatStreamEvent>("SendMessage",
                           new NodeChatStreamRequest(Guid.NewGuid(), new string(c: '\\', count: 700 * 1024))))
        {
            // Drained; the assertion below is that the send reached the service at all.
        }

        AssertEx.True(recorder.Invoked, "a fully escaped message exactly at the cap must reach the stream service");
        AssertEx.True(ConfigureServices.HubReceiveCeilingBytes(700) >= 2L * 700 * 1024, "the ceiling covers every content byte escaping to two.");
    }

    private static HubConnection CreateHubConnection(TestServerWebAppFactory factory)
    {
        return new HubConnectionBuilder()
               .WithUrl("http://localhost" + LocalApiRoutes.LocalChat.Hub, options =>
               {
                   options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                   options.AccessTokenProvider = () => Task.FromResult<string?>(factory.CreateNodeAccessToken());
                   options.Headers.Add("Origin", "http://localhost");
               })
               .WithNodeJsonProtocol()
               .Build();
    }

    private static HttpRequestMessage CreateNegotiateRequest(TestServerWebAppFactory factory)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/local/v1/chat/hub/negotiate?negotiateVersion=1")
        {
            Content = new StringContent(string.Empty)
        };
        factory.AddNodeBearerToken(request);
        request.Headers.Add("Origin", "http://localhost");
        return request;
    }

    // Records whether the hub ever reached the send path. The stream service owns every write for a turn (it persists
    // the user message on its first await), so "not invoked" IS "nothing was written".
    private sealed class RecordingNodeChatStreamService : INodeChatStreamService
    {
        public bool Invoked { get; private set; }

        /// <summary>The request the hub actually handed down, which is not always the one the client put on the wire.</summary>
        public NodeChatStreamRequest? LastRequest { get; private set; }

        public async IAsyncEnumerable<ChatStreamEvent> SendMessageAsync(NodeChatStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Invoked = true;
            LastRequest = request;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatStreamEvent
            {
                Type = ChatStreamEventTypes.AssistantCompleted,
                ConversationId = request.ConversationId,
                MessageId = request.MessageId.GetValueOrDefault(Guid.NewGuid()),
                RequestId = request.RequestId.GetValueOrDefault(Guid.NewGuid()),
                Status = NodeChatMessageStatusValues.Completed,
                Sequence = 0,
                OccurredAtUtc = 1,
                Content = "ok"
            };
        }
    }

    private sealed class DeterministicNodeChatStreamService : INodeChatStreamService
    {
        public async IAsyncEnumerable<ChatStreamEvent> SendMessageAsync(NodeChatStreamRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var messageId = request.MessageId.GetValueOrDefault(Guid.NewGuid());
            var requestId = request.RequestId.GetValueOrDefault(Guid.NewGuid());
            yield return new ChatStreamEvent
            {
                Type = ChatStreamEventTypes.AssistantStreaming,
                ConversationId = request.ConversationId,
                MessageId = messageId,
                RequestId = requestId,
                Status = NodeChatMessageStatusValues.Streaming,
                Sequence = 0,
                OccurredAtUtc = 1
            };

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();

            yield return new ChatStreamEvent
            {
                Type = ChatStreamEventTypes.AssistantDelta,
                ConversationId = request.ConversationId,
                MessageId = messageId,
                RequestId = requestId,
                Status = NodeChatMessageStatusValues.Streaming,
                Sequence = 1,
                OccurredAtUtc = 2,
                Delta = "hi",
                Content = "hi"
            };
            yield return new ChatStreamEvent
            {
                Type = ChatStreamEventTypes.AssistantCompleted,
                ConversationId = request.ConversationId,
                MessageId = messageId,
                RequestId = requestId,
                Status = NodeChatMessageStatusValues.Completed,
                Sequence = 2,
                OccurredAtUtc = 3,
                Content = "hi"
            };
        }
    }
}
