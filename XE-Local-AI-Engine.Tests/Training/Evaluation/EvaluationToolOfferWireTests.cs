namespace XE_Local_AI_Engine.Tests.Training.Evaluation;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Chat;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Training;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The tool offer evaluation sends llama-server, value for value and key for key: the chat template renders it as
///     JSON, so <c>trainlib.tools_from_config</c> must produce exactly these values in this key order.
/// </summary>
/// <remarks>
///     The factory takes no handler, so the seam is a real loopback <see cref="HttpListener" />. Options come from
///     <see cref="TrainingAiClientPolicy.CreateOptions" /> as evaluation builds them: no strict flag, so only the
///     adapter's parameter round-trip applies. Whitespace is not compared; llama-server parses the body.
///     <c>test_tools_render_exactly_what_evaluation_sends</c> in <c>tools/training/test_trainlib.py</c> asserts the SAME
///     literals; change both together.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EvaluationToolOfferWireTests
{
    private const string CompletionBody =
        "{\"id\":\"c\",\"object\":\"chat.completion\",\"created\":0,\"model\":\"test-model\","
        + "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],"
        + "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";

    private static readonly WireFixture[] Fixtures =
    [
        Fixture("null_schema", null, null,
            """{"type":"function","function":{"description":"","name":"null_schema","parameters":{"type":"object","required":[],"properties":{},"additionalProperties":false}}}"""),
        Fixture("blank_schema", "Blank.", "   ",
            """{"type":"function","function":{"description":"Blank.","name":"blank_schema","parameters":{"type":"object","required":[],"properties":{},"additionalProperties":false}}}"""),
        Fixture("open_object", "Open.", """{"type":"object"}""",
            """{"type":"function","function":{"description":"Open.","name":"open_object","parameters":{"type":"object","required":[],"properties":{},"additionalProperties":false}}}"""),
        Fixture("declared", "Weather.", """{"type":"object","properties":{"city":{"type":"string"},"days":{"type":"integer"}},"required":["city"]}""",
            """{"type":"function","function":{"description":"Weather.","name":"declared","parameters":{"type":"object","required":["city"],"properties":{"city":{"type":"string"},"days":{"type":"integer"}},"additionalProperties":false}}}"""),
        Fixture("additional_true", "Extra.", """{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":true}""",
            """{"type":"function","function":{"description":"Extra.","name":"additional_true","parameters":{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":true}}}"""),
        Fixture("nested", "Nested.", """{"type":"object","properties":{"filter":{"type":"object","properties":{"tag":{"type":"string"}}}},"required":["filter"]}""",
            """{"type":"function","function":{"description":"Nested.","name":"nested","parameters":{"type":"object","required":["filter"],"properties":{"filter":{"type":"object","properties":{"tag":{"type":"string"}}}},"additionalProperties":false}}}"""),
        Fixture("enum", "Unit.", """{"type":"object","properties":{"unit":{"type":"string","enum":["c","f"]}},"required":["unit"]}""",
            """{"type":"function","function":{"description":"Unit.","name":"enum","parameters":{"type":"object","required":["unit"],"properties":{"unit":{"type":"string","enum":["c","f"]}},"additionalProperties":false}}}"""),
        Fixture("annotated", "Lookup.", """{"description":"By id.","type":"object","properties":{"id":{"type":"string"}}}""",
            """{"type":"function","function":{"description":"Lookup.","name":"annotated","parameters":{"type":"object","required":[],"properties":{"id":{"type":"string"}},"additionalProperties":false,"description":"By id."}}}"""),
        Fixture("untyped", "Untyped.", """{"properties":{"x":{"type":"string"}}}""",
            """{"type":"function","function":{"description":"Untyped.","name":"untyped","parameters":{"type":"object","required":[],"properties":{"x":{"type":"string"}},"additionalProperties":false}}}""")
    ];

    [Test]
    public async Task EvaluationOffer_ReachesTheWireInTheShapeTrainingRenders()
    {
        using var server = CapturingServer.Start(CompletionBody, "application/json");
        using var client = new OpenAiInferenceChatClientFactory().CreateChatClient(server.BaseAddress, "test-model").WithProviderTelemetry();
        var offers = Fixtures.Select(static fixture => (AITool)new DeclaredOnlyAIFunction(fixture.Name, fixture.Description, fixture.Schema)).ToList();

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            TrainingAiClientPolicy.CreateOptions("test-model", temperature: 0f, offers),
            CancellationToken.None);

        using var body = JsonDocument.Parse(AssertEx.NotNull(server.CapturedBody));
        // Compact re-serialization keeps every value and the key order and drops only the adapter's indentation.
        var wire = string.Join('\n', body.RootElement.GetProperty("tools").EnumerateArray().Select(static tool => JsonSerializer.Serialize(tool)));
        AssertEx.Equal(string.Join('\n', Fixtures.Select(static fixture => fixture.Wire)), wire, $"the offer reached the wire as:\n{wire}");
    }

    private static WireFixture Fixture(string name, string? description, string? schema, string wire) =>
        new()
        {
            Name = name,
            Description = description,
            Schema = schema,
            Wire = wire
        };

    /// <summary>A tool as the dataset snapshot stores it, and the <c>tools[]</c> entry evaluation sends for it.</summary>
    private sealed class WireFixture
    {
        public required string Name { get; init; }

        public required string? Description { get; init; }

        public required string? Schema { get; init; }

        public required string Wire { get; init; }
    }
}
