namespace XE_Local_AI_Engine.Tests.Providers.OpenAICompatible;

using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.CodexOAuth.Implementation;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Providers.OpenAICompatible.Core;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

#pragma warning disable OPENAI001 // The builder takes the experimental Responses effort type.
/// <summary>
///     The shared stateless Responses builder, asserted on the body the real MEAI Responses adapter serializes over a
///     recording transport, because what matters is which fields reach the wire, not what the options object holds.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class OpenAICompatibleResponsesRequestTests
{
    private static readonly Uri BaseAddress = new("http://127.0.0.1:1/v1/");

    [Test]
    public async Task Stateless_WithReasoning_SendsStoreFalseTheSummaryTheEffortAndTheEncryptedInclude()
    {
        var root = await SendAsync(OpenAICompatibleResponsesRequest.Stateless(options: null,
            includeReasoning: true,
            ResponseReasoningEffortLevel.High,
            parallelToolCalls: false));

        AssertEx.Equal(JsonValueKind.False, root.GetProperty("store").ValueKind);
        AssertEx.False(root.TryGetProperty("previous_response_id", out _), "a stateless request must not reference a stored response.");
        AssertEx.False(root.TryGetProperty("conversation", out _), "a stateless request must not reference a conversation.");
        var reasoning = root.GetProperty("reasoning");
        AssertEx.Equal("auto", reasoning.GetProperty("summary").GetString());
        AssertEx.Equal("high", reasoning.GetProperty("effort").GetString());
        AssertEx.Contains(root.GetProperty("include").EnumerateArray().Select(static item => item.GetString()), "reasoning.encrypted_content");
        AssertEx.Equal(JsonValueKind.False, root.GetProperty("parallel_tool_calls").ValueKind);
    }

    [Test]
    public async Task Stateless_WithoutReasoning_OmitsTheReasoningBlockAndTheIncludeButKeepsStoreFalse()
    {
        // A model that does not reason may answer 400 to either field, so neither rides, and the effort is ignored.
        var root = await SendAsync(OpenAICompatibleResponsesRequest.Stateless(options: null,
            includeReasoning: false,
            ResponseReasoningEffortLevel.High,
            parallelToolCalls: null));

        AssertEx.Equal(JsonValueKind.False, root.GetProperty("store").ValueKind);
        AssertEx.False(root.TryGetProperty("reasoning", out _), "no reasoning block may be sent for a non-reasoning model.");
        AssertEx.False(root.TryGetProperty("include", out _), "no include may be sent for a non-reasoning model.");
        AssertEx.False(root.TryGetProperty("parallel_tool_calls", out _), "an unset parallel_tool_calls is left to the adapter.");
    }

    [Test]
    public async Task Stateless_WhenTheTypedReasoningDisagrees_TheBuildersEffortWins()
    {
        // The adapter maps ChatOptions.Reasoning only when the raw options carry no reasoning block of their own.
        var options = new ChatOptions
        {
            Reasoning = new ReasoningOptions
            {
                Effort = ReasoningEffort.Low
            }
        };

        var root = await SendAsync(OpenAICompatibleResponsesRequest.Stateless(options,
            includeReasoning: true,
            ResponseReasoningEffortLevel.High,
            parallelToolCalls: null));

        AssertEx.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Test]
    public async Task Stateless_WithoutReasoning_LetsALeftoverTypedReasoningThrough()
    {
        // Why callers clear ChatOptions.Reasoning before building: with no raw reasoning block the adapter falls back to
        // the typed one, so a non-reasoning model would still be sent an effort.
        var options = new ChatOptions
        {
            Reasoning = new ReasoningOptions
            {
                Effort = ReasoningEffort.Medium
            }
        };

        var root = await SendAsync(OpenAICompatibleResponsesRequest.Stateless(options,
            includeReasoning: false,
            effort: null,
            parallelToolCalls: null));

        AssertEx.Equal("medium", root.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Test]
    public void Stateless_DecoratesTheGivenInstanceAndCreatesOneWhenNull()
    {
        var options = new ChatOptions();

        AssertEx.True(ReferenceEquals(options, OpenAICompatibleResponsesRequest.Stateless(options, includeReasoning: false, effort: null, parallelToolCalls: null)));
        AssertEx.NotNull(OpenAICompatibleResponsesRequest.Stateless(options: null, includeReasoning: false, effort: null, parallelToolCalls: null)
                                                         .RawRepresentationFactory);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FollowUp_LeavesStoredReasoningLocalAndPreservesTheAnswer(bool codex, bool streaming)
    {
        var recorder = new OpenAiWireRecorder
        {
            Responder = _ => OpenAiWireRecorder.ResponsesResult("ok", streaming)
        };
        var registry = new FakeExternalProviderRegistry().Add(ExternalProviderTestData.Connection(),
            ExternalProviderTestData.Model(supportsReasoning: true, apiSurface: ExternalProviderApiSurface.Responses));
        using var handler = codex ? recorder.CreateHandler() : null;
        using var http = handler is null ? null : new HttpClient(handler, disposeHandler: false);
        using IChatClient client = http is null
            ? new ExternalOpenAiChatClient(registry, ExternalProviderTestData.ModelId, recorder.CreateHandler)
            : new CodexStoreDisabledChatClient(CodexChatClientConstruction.Build(BaseAddress, http, "gpt-5.4"), "gpt-5.4");

        var reasoning = new TextReasoningContent("private summary");
        var prior = new ChatMessage(ChatRole.Assistant, [reasoning, new TextContent("visible answer")]);
        ChatMessage[] history =
        [
            new(ChatRole.User, "first"),
            new(ChatRole.Assistant, [new TextReasoningContent("reasoning only")]),
            prior,
            new(ChatRole.User, "next")
        ];

        var response = streaming
            ? await client.GetStreamingResponseAsync(history).ToChatResponseAsync(CancellationToken.None)
            : await client.GetResponseAsync(history);

        AssertEx.Equal("ok", response.Text);
        var json = AssertEx.NotNull(recorder.LastRequest.Body);
        AssertEx.False(json.Contains("private summary", StringComparison.Ordinal));
        AssertEx.False(json.Contains("reasoning only", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(json);
        var input = body.RootElement.GetProperty("input");
        AssertEx.Equal(3, input.GetArrayLength());
        AssertEx.Equal("assistant", input[1].GetProperty("role").GetString());
        AssertEx.True(input[1].GetRawText().Contains("visible answer", StringComparison.Ordinal));
        AssertEx.Equal(2, prior.Contents.Count);
        AssertEx.True(ReferenceEquals(reasoning, prior.Contents[0]));
        AssertEx.Equal(1, history[1].Contents.Count);
    }

    [Test]
    public void WithoutStoredReasoning_KeepsStreamedContinuationAndMessageIdentity()
    {
        var continuation = new TextReasoningContent("signed summary")
        {
            ProtectedData = "opaque continuation"
        };
        var message = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("stored summary"), continuation])
        {
            MessageId = "prior"
        };

        var filtered = OpenAICompatibleResponsesRequest.WithoutStoredReasoning([message]).Single();

        AssertEx.Equal(message.MessageId, filtered.MessageId);
        AssertEx.True(ReferenceEquals(continuation, filtered.Contents.Single()));
        AssertEx.Equal(2, message.Contents.Count);
    }

    private static async Task<JsonElement> SendAsync(ChatOptions options)
    {
        var recorder = new OpenAiWireRecorder
        {
            Responder = static _ => OpenAiWireRecorder.ResponsesResult("ok")
        };
#pragma warning disable CA2000 // The handler, HttpClient and transport all transfer to the chat client, which owns them.
        using var chat = OpenAICompatibleClientFactory.CreateResponsesChatClient(BaseAddress,
            "test-model",
            apiKey: null,
            TimeSpan.FromSeconds(30),
            new HttpClientPipelineTransport(new HttpClient(recorder.CreateHandler(), disposeHandler: true)));
#pragma warning restore CA2000

        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None);

        AssertEx.Equal("ok", response.Text);
        AssertEx.Equal("http://127.0.0.1:1/v1/responses", recorder.LastRequest.Uri?.AbsoluteUri);
        using var body = JsonDocument.Parse(AssertEx.NotNull(recorder.LastRequest.Body));
        return body.RootElement.Clone();
    }
}
#pragma warning restore OPENAI001
