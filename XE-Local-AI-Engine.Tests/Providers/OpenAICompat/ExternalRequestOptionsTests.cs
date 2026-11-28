namespace XE_Local_AI_Engine.Tests.Providers.OpenAICompat;

using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.AI.Agent.Chat;
using XE_Local_AI_Engine.AI.Agent.Configuration;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Providers.OpenAICompatible.Core;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The declared thinking switch, thinking budget and default sampling of an external model, asserted on the request
///     that actually left the process, plus the guarantee that an undeclared model's request does not change at all.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ExternalRequestOptionsTests
{
    private const int MaxOutputTokens = 3000;
    private const int HighBudget = 24576;

    // Unspecified, explicit off and a graded level: the three effort shapes a turn can carry.
    private static readonly string?[] Efforts = [null, "none", "high"];

    public static IEnumerable<Func<ExternalProviderApiSurface>> Surfaces()
    {
        yield return static () => ExternalProviderApiSurface.ChatCompletions;
        yield return static () => ExternalProviderApiSurface.Responses;
    }

    [Test]
    public void UndeclaredV3Model_LeavesTheOptionsInstanceUntouched()
    {
        var model = StoredV3Model(ExternalProviderApiSurface.ChatCompletions);
        foreach (var effort in Efforts)
        {
            var options = TurnOptions(effort);

            // The same instance is what makes the request byte-identical: nothing downstream of the seam changes.
            AssertEx.True(ReferenceEquals(options, ExternalRequestOptions.Apply(options, model)), $"effort {effort}: options must pass through.");
        }

        AssertEx.Null(ExternalRequestOptions.Apply(options: null, model));
    }

    [Test]
    [MethodDataSource(nameof(Surfaces))]
    public async Task UndeclaredV3Model_SendsNoNewFieldAndKeepsTheCompletionCap(ExternalProviderApiSurface surface)
    {
        foreach (var effort in Efforts)
        {
            using var body = await SendAsync(StoredV3Model(surface), TurnOptions(effort), surface);
            var root = body.RootElement;

            AssertEx.False(root.TryGetProperty("chat_template_kwargs", out _), $"effort {effort}: no thinking switch");
            AssertEx.False(root.TryGetProperty("thinking_token_budget", out _), $"effort {effort}: no thinking budget");
            AssertEx.False(root.TryGetProperty("top_k", out _), $"effort {effort}: no top_k");
            AssertEx.False(root.TryGetProperty("temperature", out _), $"effort {effort}: no temperature");
            var capField = surface == ExternalProviderApiSurface.Responses ? "max_output_tokens" : "max_completion_tokens";
            AssertEx.Equal(MaxOutputTokens, root.GetProperty(capField).GetInt32());
        }
    }

    [Test]
    public async Task SwitchModel_EffortNone_SendsThinkingOffAndNoBudget()
    {
        using var body = await SendAsync(SwitchModel(), TurnOptions("none"));

        AssertEx.False(EnableThinking(body));
        AssertEx.False(body.RootElement.TryGetProperty("thinking_token_budget", out _), "thinking off carries no budget.");
    }

    [Test]
    public async Task SwitchModel_EffortHigh_SendsThinkingOnAndTheClampedBudget()
    {
        using var body = await SendAsync(SwitchModel(contextLength: 16384), TurnOptions("high"));

        AssertEx.True(EnableThinking(body));
        AssertEx.Equal(8192, body.RootElement.GetProperty("thinking_token_budget").GetInt32());
        AssertEx.Equal("high", body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Test]
    public async Task SwitchModel_WithNoThinkValue_SendsThinkingOff()
    {
        // A caller outside the agent factories sends no think value: it must not inherit a template that thinks by default.
        using var withoutOptions = await SendAsync(SwitchModel(), options: null);
        using var withoutThink = await SendAsync(SwitchModel(), new ChatOptions
        {
            MaxOutputTokens = MaxOutputTokens
        });

        AssertEx.False(EnableThinking(withoutOptions));
        AssertEx.False(EnableThinking(withoutThink));
        AssertEx.False(withoutThink.RootElement.TryGetProperty("thinking_token_budget", out _));
    }

    [Test]
    public async Task SwitchModel_RegisteredDefaultNone_WithAnUnspecifiedTurnEffort_SendsThinkingOffAndNoBudget()
    {
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ExternalProviderConstants.ThinkKey] = true,
                [ExternalProviderConstants.ReasoningBudgetMarkerKey] = 4096
            }
        };

        using var body = await SendAsync(SwitchModel(defaultEffort: "none"), options);

        AssertEx.False(EnableThinking(body));
        AssertEx.False(body.RootElement.TryGetProperty("thinking_token_budget", out _));
    }

    [Test]
    [Arguments(16385, HighBudget, 8192)]
    [Arguments(16384, 2048, 2048)]
    [Arguments(null, HighBudget, HighBudget)]
    public async Task SwitchModel_Budget_IsClampedToHalfTheDeclaredWindow(int? contextLength, int marker, int expected)
    {
        var options = TurnOptions("high");
        options.AdditionalProperties![ExternalProviderConstants.ReasoningBudgetMarkerKey] = marker;

        using var body = await SendAsync(SwitchModel(contextLength: contextLength), options);

        AssertEx.Equal(expected, body.RootElement.GetProperty("thinking_token_budget").GetInt32());
    }

    [Test]
    public async Task SwitchModel_WithoutADeclaredBudget_SendsTheSwitchOnly()
    {
        using var body = await SendAsync(SwitchModel() with
        {
            ThinkingBudget = false
        }, TurnOptions("high"));

        AssertEx.True(EnableThinking(body));
        AssertEx.False(body.RootElement.TryGetProperty("thinking_token_budget", out _));
    }

    [Test]
    public async Task SwitchModel_OnTheResponsesSurface_SendsNoChatCompletionsField()
    {
        var model = SwitchModel() with
        {
            ApiSurface = ExternalProviderApiSurface.Responses,
            Sampling = new ExternalProviderSamplingDefaults
            {
                TopK = 20
            }
        };

        using var body = await SendAsync(model, TurnOptions("high"), ExternalProviderApiSurface.Responses);

        AssertEx.False(body.RootElement.TryGetProperty("chat_template_kwargs", out _));
        AssertEx.False(body.RootElement.TryGetProperty("thinking_token_budget", out _));
        AssertEx.False(body.RootElement.TryGetProperty("top_k", out _));
    }

    [Test]
    public async Task SwitchModel_ASecondToolRound_SendsTheBudgetNarrowedForThatRound()
    {
        var recorder = new OpenAiWireRecorder();
        var registry = new FakeExternalProviderRegistry().Add(ExternalProviderTestData.Connection(), SwitchModel(contextLength: 16384));
        using var external = new ExternalOpenAiChatClient(registry, ExternalProviderTestData.ModelId, recorder.CreateHandler);
        using var markers = new MarkerRecordingChatClient(external);
        using var sut = new ProviderCallBudgetChatClient(markers, NullLogger<ProviderCallBudgetChatClient>.Instance);
        var options = TurnOptions("high");
        options.AdditionalProperties!["num_ctx"] = 16384;
        List<ChatMessage> history = [new(ChatRole.User, "hi")];

        using (ProviderCallBudget.BeginScope(new ProviderCallBudgetOptions
               {
                   ReservedOutputTokenFloor = 0
               }))
        {
            _ = await sut.GetResponseAsync(history, options);
            // The second round carries a long tool result, which leaves less room for thinking.
            history.Add(new ChatMessage(ChatRole.User, new string('x', 20000)));
            _ = await sut.GetResponseAsync(history, options);
        }

        var sent = recorder.Requests.Select(static request => SentBudget(request)).ToList();
        AssertEx.Equal(2, sent.Count);
        AssertEx.Equal(Math.Min(markers.Markers[0], 8192), sent[0]);
        AssertEx.Equal(Math.Min(markers.Markers[1], 8192), sent[1]);
        AssertEx.True(sent[1] < sent[0], $"the second round's budget ({sent[1]}) must be the narrowed one, below the first ({sent[0]}).");
    }

    [Test]
    public async Task Sampling_FillsOnlyUnsetValues_AndTheTurnTopKWins()
    {
        var model = SamplingModel();
        var options = new ChatOptions
        {
            Temperature = 0.2f,
            TopK = 5
        };

        using var body = await SendAsync(model, options);
        var root = body.RootElement;

        AssertEx.Equal(0.2f, root.GetProperty("temperature").GetSingle());
        AssertEx.Equal(0.95f, root.GetProperty("top_p").GetSingle());
        AssertEx.Equal(1.5f, root.GetProperty("presence_penalty").GetSingle());
        AssertEx.Equal(5, root.GetProperty("top_k").GetInt32());
        AssertEx.False(root.TryGetProperty("chat_template_kwargs", out _), "a sampling-only model declares no switch.");
    }

    [Test]
    public async Task Sampling_WithNullOptions_SendsTheDeclaredDefaults()
    {
        using var body = await SendAsync(SamplingModel(), options: null);
        var root = body.RootElement;

        AssertEx.Equal(0.6f, root.GetProperty("temperature").GetSingle());
        AssertEx.Equal(20, root.GetProperty("top_k").GetInt32());
    }

    [Test]
    public async Task APriorRawRepresentationFactory_IsComposed_AndTheCallerOptionsAreNotMutated()
    {
        var prior = OpenAICompatibleRequestBody.Chain(TurnOptions("high"), static body => OpenAICompatibleRequestBody.SetField(body, "$.min_p", 0.05f));
        var priorFactory = prior.RawRepresentationFactory;
        var propertyCount = prior.AdditionalProperties!.Count;

        using var body = await SendAsync(SwitchModel() with
        {
            Sampling = new ExternalProviderSamplingDefaults
            {
                Temperature = 0.6f
            }
        }, prior);

        AssertEx.Equal(0.05f, body.RootElement.GetProperty("min_p").GetSingle());
        AssertEx.True(EnableThinking(body));
        AssertEx.True(ReferenceEquals(priorFactory, prior.RawRepresentationFactory), "the caller's factory must not be replaced.");
        AssertEx.Null(prior.Temperature);
        AssertEx.Equal(propertyCount, prior.AdditionalProperties.Count);
    }

    /// <summary>What an agent factory puts on a thinking turn, with a non-default answer cap and an explicit output limit.</summary>
    private static ChatOptions TurnOptions(string? effort)
    {
        var properties = new AdditionalPropertiesDictionary
        {
            // The agent factory's think values: false for none, the level for a graded effort, true when unspecified.
            [ExternalProviderConstants.ThinkKey] = effort switch
            {
                "none" => (object)false,
                null => true,
                _ => effort
            },
            ["xe.default_output_cap"] = MaxOutputTokens
        };
        if (effort is not null)
        {
            properties[ExternalProviderConstants.ReasoningEffortMarkerKey] = effort;
        }

        if (effort != "none")
        {
            properties[ExternalProviderConstants.ReasoningBudgetMarkerKey] = HighBudget;
        }

        return new ChatOptions
        {
            MaxOutputTokens = MaxOutputTokens,
            AdditionalProperties = properties
        };
    }

    /// <summary>A model read back from the exact member set a schema-3 build wrote before the thinking and sampling declarations.</summary>
    private static ExternalProviderModelDescriptor StoredV3Model(ExternalProviderApiSurface surface)
    {
        var json = $$"""
                     {"wireId":"{{ExternalProviderTestData.WireId}}","displayName":null,"contextLength":16384,"supportsTools":true,
                      "supportsVision":null,"supportsReasoning":true,"supportsReasoningEffort":true,"defaultReasoningEffort":"high",
                      "apiSurface":{{(int)surface}}}
                     """;
        var stored = AssertEx.NotNull(JsonSerializer.Deserialize<StoredExternalProviderModel>(json, JsonSerializerOptions.Web));
        return ExternalProviderStore.ToDescriptor(stored);
    }

    private static ExternalProviderModelDescriptor SwitchModel(int? contextLength = 16384, string? defaultEffort = null)
    {
        return ExternalProviderTestData.Model(supportsEffort: true, defaultEffort, contextLength, supportsReasoning: true) with
        {
            ThinkingSwitch = true,
            ThinkingBudget = true
        };
    }

    private static ExternalProviderModelDescriptor SamplingModel()
    {
        return ExternalProviderTestData.Model() with
        {
            Sampling = new ExternalProviderSamplingDefaults
            {
                Temperature = 0.6f,
                TopP = 0.95f,
                TopK = 20,
                PresencePenalty = 1.5f
            }
        };
    }

    private static int SentBudget(RecordedRequest request)
    {
        using var body = JsonDocument.Parse(AssertEx.NotNull(request.Body));
        return body.RootElement.GetProperty("thinking_token_budget").GetInt32();
    }

    private static bool EnableThinking(JsonDocument body)
    {
        return body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean();
    }

    private static async Task<JsonDocument> SendAsync(ExternalProviderModelDescriptor model,
        ChatOptions? options,
        ExternalProviderApiSurface surface = ExternalProviderApiSurface.ChatCompletions)
    {
        var recorder = new OpenAiWireRecorder();
        if (surface == ExternalProviderApiSurface.Responses)
        {
            recorder.Responder = static _ => OpenAiWireRecorder.ResponsesResult("ok");
        }

        var registry = new FakeExternalProviderRegistry().Add(ExternalProviderTestData.Connection(), model);
        using var client = new ExternalOpenAiChatClient(registry, ExternalProviderTestData.ModelId, recorder.CreateHandler);

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None);
        return JsonDocument.Parse(AssertEx.NotNull(recorder.LastRequest.Body));
    }

    /// <summary>Records the budget marker each round hands the external client, after the budget layer narrowed it.</summary>
    private sealed class MarkerRecordingChatClient : DelegatingChatClient
    {
        public MarkerRecordingChatClient(IChatClient inner) : base(inner)
        {
        }

        public List<int> Markers { get; } = [];

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var marker = 0;
            AssertEx.True(options?.AdditionalProperties is { } properties
                          && properties.TryGetValue(ExternalProviderConstants.ReasoningBudgetMarkerKey, out marker),
                "every round carries the budget marker.");
            Markers.Add(marker);
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
