namespace XE_Local_AI_Engine.Tests.Training.Evaluation;

using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Chat;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Training;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     What evaluation's OpenAI adapter does with each unusual parameter-schema shape, one loopback request per shape:
///     the <c>parameters</c> it sends, or that it throws before sending anything. <see cref="ToolSchemaWireCheck" />
///     refuses exactly the shapes that throw, plus the null root.
/// </summary>
/// <remarks>
///     Same seam as <see cref="EvaluationToolOfferWireTests" />. The adapter matches <c>type</c>, <c>required</c>,
///     <c>properties</c> and <c>additionalProperties</c> case-insensitively, the last duplicate wins, a null value for
///     the first three leaves the member out, and <c>required</c> loses duplicates. <c>test_wire_parameters_matches_the_adapter</c>
///     in <c>tools/training/test_trainlib.py</c> asserts the SAME literals for every shape that is sent; change both together.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EvaluationToolSchemaShapeWireTests
{
    private const string CompletionBody =
        "{\"id\":\"c\",\"object\":\"chat.completion\",\"created\":0,\"model\":\"test-model\","
        + "\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],"
        + "\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";

    private const string Throws = "throws";

    /// <summary>An integer literal with 401 digits: as exact as JSON allows, past the double range all the same.</summary>
    private static readonly string BigInteger = "1" + new string('0', 400);

    /// <summary>Kept literally by <c>test_trainlib.py</c>'s refusal test too; change both together.</summary>
    private static readonly string OverflowingNumbers =
        """{"type":"object","properties":{"n":{"type":"number","maximum":1e400,"minimum":-1E+400}},"x-big":""" + BigInteger + "}";

    // Schema as the snapshot stores it => the parameters the adapter sends, or Throws.
    private static readonly Shape[] Shapes =
    [
        // Non-object roots.
        Pin("""[{"type":"string"}]""", Throws),
        Pin("\"object\"", Throws),
        Pin("true", Throws),
        Pin("42", Throws),
        Pin("null", "null"),
        // Root type.
        Pin("""{"type":["object","null"],"properties":{"q":{"type":"string"}}}""", Throws),
        Pin("""{"type":5}""", Throws),
        Pin("""{"Type":5}""", Throws),
        Pin("""{"type":"string"}""", """{"type":"string","required":[],"properties":{},"additionalProperties":false}"""),
        Pin("""{"type":null}""", """{"required":[],"properties":{},"additionalProperties":false}"""),
        // Required.
        Pin("""{"type":"object","required":"q","properties":{"q":{"type":"string"}}}""", Throws),
        Pin("""{"type":"object","required":[1],"properties":{"q":{"type":"string"}}}""", Throws),
        Pin("""{"type":"object","required":["q",null],"properties":{"q":{"type":"string"}}}""",
            """{"type":"object","required":["q",null],"properties":{"q":{"type":"string"}},"additionalProperties":false}"""),
        Pin("""{"type":"object","required":["q","q"],"properties":{"q":{"type":"string"}}}""",
            """{"type":"object","required":["q"],"properties":{"q":{"type":"string"}},"additionalProperties":false}"""),
        Pin("""{"type":"object","properties":{"q":{"type":"string"}},"required":null}""",
            """{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":false}"""),
        // Properties.
        Pin("""{"type":"object","properties":[]}""", Throws),
        Pin("""{"type":"object","properties":"q"}""", Throws),
        Pin("""{"type":"object","properties":{"q":true}}""", """{"type":"object","required":[],"properties":{"q":true},"additionalProperties":false}"""),
        Pin("""{"type":"object","properties":null}""", """{"type":"object","required":[],"additionalProperties":false}"""),
        // additionalProperties: any value passes through, a schema included.
        Pin("""{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":{"type":"string"}}""",
            """{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":{"type":"string"}}"""),
        Pin("""{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":"no"}""",
            """{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":"no"}"""),
        Pin("""{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":null}""",
            """{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":null}"""),
        Pin("""{"type":"object","properties":{"tags":{"type":"object","additionalProperties":{"type":"string"}}}}""",
            """{"type":"object","required":[],"properties":{"tags":{"type":"object","additionalProperties":{"type":"string"}}},"additionalProperties":false}"""),
        // Key spelling, duplicates and other keywords.
        Pin("""{"Description":"d","Type":"string","Properties":{"q":{}},"Required":["q"],"AdditionalProperties":true}""",
            """{"type":"string","required":["q"],"properties":{"q":{}},"additionalProperties":true,"Description":"d"}"""),
        Pin("""{"type":"object","TYPE":"string","properties":{"a":{}},"PROPERTIES":{"b":{}}}""",
            """{"type":"string","required":[],"properties":{"b":{}},"additionalProperties":false}"""),
        Pin("""{"type":"object","properties":{"q":{"type":"string"},"q":{"type":"integer"}}}""",
            """{"type":"object","required":[],"properties":{"q":{"type":"integer"}},"additionalProperties":false}"""),
        Pin("""{"type":"object","title":"a","title":"b"}""", """{"type":"object","required":[],"properties":{},"additionalProperties":false,"title":"b"}"""),
        Pin("""{"type":"object","TYPE":"array","type":"string"}""", """{"type":"string","required":[],"properties":{},"additionalProperties":false}"""),
        Pin("""{"title":"a","type":"object","x-a":1,"title":"b"}""",
            """{"type":"object","required":[],"properties":{},"additionalProperties":false,"title":"b","x-a":1}"""),
        // Unicode look-alikes, a dotless i (written I) and a long s (written S), upper-case to a keyword in Python but name
        // none here; the wire escapes them.
        LookAlike("""{"type":"object","requIred":["q"],"properties":{"q":{"type":"string"}}}""",
            """{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":false,"requIred":["q"]}"""),
        LookAlike("""{"type":"object","propertieS":{"q":{}},"additionalPropertieS":true}""",
            """{"type":"object","required":[],"properties":{},"additionalProperties":false,"propertieS":{"q":{}},"additionalPropertieS":true}"""),
        // Nesting: the root object is level 1; past System.Text.Json's default MaxDepth (64) the parse fails and the
        // schema falls back to the open object.
        Pin(Deep(arrays: 63), """{"type":"object","required":[],"properties":{},"additionalProperties":false,"x-deep":""" + Arrays(63) + "}"),
        Pin(Deep(arrays: 64), """{"type":"object","required":[],"properties":{},"additionalProperties":false}"""),
        Pin("""{"type":"object","$schema":"http://json-schema.org/draft-07/schema#","x-extra":{"a":1}}""",
            """{"type":"object","required":[],"properties":{},"additionalProperties":false,"$schema":"http://json-schema.org/draft-07/schema#","x-extra":{"a":1}}"""),
        // An escaped lone surrogate parses but is no text: the adapter throws on it in any string or name, nested ones too.
        Pin("""{"type":"object","required":["\uD800"],"properties":{"q":{"type":"string"}}}""", Throws),
        Pin("""{"type":"\uD800"}""", Throws),
        Pin("""{"type":"object","properties":{"\uDC00":{"type":"string"}}}""", Throws),
        Pin("""{"type":"object","\uD800":1}""", Throws),
        Pin("""{"type":"object","title":"\uD800"}""", Throws),
        Pin("""{"type":"object","properties":{"q":{"type":"string","enum":["a","\uD800"]}}}""", Throws),
        Pin("""{"type":"object","additionalProperties":{"\uD800":1}}""", Throws),
        // A finite JSON number past the double range: the reader keeps its text, so the adapter sends the literal (the
        // overflowing-number rule refuses it anyway, as llama-server would).
        Pin(OverflowingNumbers, """{"type":"object","required":[],"properties":{"n":{"type":"number","maximum":1e400,"minimum":-1E+400}},"additionalProperties":false,"x-big":"""
                                + BigInteger + "}"),
        Pin("{}", """{"type":"object","required":[],"properties":{},"additionalProperties":false}"""),
        // Blank and unparseable schemas fall back to the open object.
        Pin("", """{"type":"object","required":[],"properties":{},"additionalProperties":false}"""),
        Pin("  ", """{"type":"object","required":[],"properties":{},"additionalProperties":false}"""),
        Pin("{not json", """{"type":"object","required":[],"properties":{},"additionalProperties":false}""")
    ];

    [Test]
    public async Task EachSchemaShape_ReachesTheWireAsPinned()
    {
        var mismatches = new List<string>();
        foreach (var shape in Shapes)
        {
            var actual = await SendAsync(shape.Schema);
            if (!string.Equals(shape.Wire, actual, StringComparison.Ordinal))
            {
                mismatches.Add($"{shape.Schema}\n  pinned: {shape.Wire}\n  actual: {actual}");
            }
        }

        AssertEx.Empty(mismatches, string.Join('\n', mismatches));
    }

    [Test]
    public void WireCheck_RefusesExactlyTheShapesTheAdapterCannotSend()
    {
        foreach (var shape in Shapes)
        {
            var refusal = ToolSchemaWireCheck.RefusalOrNull("probe", shape.Schema);
            if (shape.Wire is Throws or "null" || HasNonObjectRootType(shape.Wire) || ReferenceEquals(shape.Schema, OverflowingNumbers))
            {
                AssertEx.Contains(AssertEx.NotNull(refusal, $"{shape.Schema} must be refused"), "'probe'");
            }
            else
            {
                AssertEx.Null(refusal, $"{shape.Schema} is sendable and must pass: {refusal}");
            }
        }
    }

    [Test]
    public void WireSchema_IsExactlyThePinnedWire_ForEveryShapeTheAdapterSends()
    {
        // The argument validators read WireSchema, so it must be what the model was offered, defaults included.
        var mismatches = new List<string>();
        foreach (var shape in Shapes.Where(static shape => shape.Wire != Throws))
        {
            var actual = JsonSerializer.Serialize(ToolSchemaWireCheck.WireSchema(shape.Schema));
            if (!string.Equals(shape.Wire, actual, StringComparison.Ordinal))
            {
                mismatches.Add($"{shape.Schema}\n  pinned: {shape.Wire}\n  actual: {actual}");
            }
        }

        AssertEx.Empty(mismatches, string.Join('\n', mismatches));
    }

    [Test]
    public async Task NullRootRule_RefusesANullRoot_ThatTheAdapterWouldSendAsNullParameters()
    {
        AssertEx.Equal("null", await SendAsync("null"), "the adapter itself sends a null root; the rule is the stricter one");

        AssertEx.Equal("The parameter schema of tool 'probe' cannot be sent to a model: " + ToolSchemaWireCheck.NullRootProblem,
            ToolSchemaWireCheck.RefusalOrNull("probe", "null"));
        AssertEx.Equal("The parameter schema of tool 'probe' cannot be sent to a model: its root is not a JSON object.",
            ToolSchemaWireCheck.RefusalOrNull("probe", "[]"),
            "other non-object roots throw in the adapter and keep their own reason");
    }

    [Test]
    public async Task NonObjectRootTypeRule_RefusesARootTypeTheAdapterSendsAsIs()
    {
        AssertEx.Equal("""{"type":"string","required":[],"properties":{},"additionalProperties":false}""", await SendAsync("""{"type":"string"}"""),
            "the adapter offers the model a string root; the rule is the stricter one");

        AssertEx.Equal("The parameter schema of tool 'probe' cannot be sent to a model: " + ToolSchemaWireCheck.NonObjectRootTypeProblem,
            ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":"object","TYPE":"array","type":"string"}"""));
        AssertEx.Null(ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":"string","Type":"object"}"""), "the last spelling wins, as on the wire");
        AssertEx.Null(ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":null}"""), "a null type is left out of the wire");
    }

    [Test]
    [Arguments("""{"type":"object","maximum":1e400}""")]
    [Arguments("""{"type":"object","properties":{"n":{"enum":[1,-1E+400]}}}""")]
    [Arguments("""{"type":"object","x":[[{"y":1e309}]]}""")]
    public void OverflowingNumberRule_RefusesANumberPastTheDoubleRange_ThatTheAdapterSendsAsWritten(string schema) =>
        AssertEx.Equal("The parameter schema of tool 'probe' cannot be sent to a model: " + ToolSchemaWireCheck.OverflowingNumberProblem,
            ToolSchemaWireCheck.RefusalOrNull("probe", schema));

    [Test]
    public void OverflowingNumberRule_PassesTheLargestFiniteDoubleAndALongExactDecimal()
    {
        AssertEx.Null(ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":"object","maximum":1.7976931348623157e308,"minimum":-1e-400}"""));
        AssertEx.Null(ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":"object","maximum":12345678901234567890123456789}"""));
    }

    [Test]
    public void UnreadableTextRule_NamesTheLoneSurrogate_AndPassesASurrogatePair()
    {
        AssertEx.Equal("The parameter schema of tool 'probe' cannot be sent to a model: " + ToolSchemaWireCheck.UnreadableTextProblem,
            ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":"object","required":["\uD800"],"properties":{"q":{"type":"string"}}}"""));
        AssertEx.Null(ToolSchemaWireCheck.RefusalOrNull("probe", """{"type":"object","title":"😀"}"""), "a surrogate pair is ordinary text");
    }

    /// <summary>The non-object root-type rule's shapes: sent, but with a root <c>type</c> other than <c>"object"</c>.</summary>
    private static bool HasNonObjectRootType(string wire)
    {
        using var document = JsonDocument.Parse(wire);
        return document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                                                                         && !string.Equals(type.GetString(), "object", StringComparison.Ordinal);
    }

    private static async Task<string> SendAsync(string schema)
    {
        using var server = CapturingServer.Start(CompletionBody, "application/json");
        using var client = new OpenAiInferenceChatClientFactory().CreateChatClient(server.BaseAddress, "test-model").WithProviderTelemetry();
        try
        {
            _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")],
                TrainingAiClientPolicy.CreateOptions("test-model", temperature: 0f, [new DeclaredOnlyAIFunction("probe", "Probe.", schema)]),
                CancellationToken.None);
        }
        catch (JsonException)
        {
            AssertEx.Null(server.CapturedBody, "a throwing schema must fail before any request is sent");
            return Throws;
        }

        // The body nests the parameters a few levels down, so the deepest pinned schema exceeds the default limit here.
        using var body = JsonDocument.Parse(AssertEx.NotNull(server.CapturedBody),
            new JsonDocumentOptions
            {
                MaxDepth = 256
            });
        // Compact re-serialization keeps every value and the key order and drops only the adapter's indentation.
        return JsonSerializer.Serialize(body.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("parameters"));
    }

    /// <summary>A schema object whose <c>x-deep</c> member nests <paramref name="arrays" /> empty arrays.</summary>
    private static string Deep(int arrays) =>
        """{"type":"object","x-deep":""" + Arrays(arrays) + "}";

    private static string Arrays(int count) =>
        new string('[', count) + new string(']', count);

    /// <summary>A pin whose I and S stand for a dotless i and a long s: raw in the schema, JSON-escaped on the wire.</summary>
    private static Shape LookAlike(string schema, string wire) =>
        Pin(schema.Replace('I', (char)0x131).Replace('S', (char)0x17F),
            wire.Replace("I", "\\u0131", StringComparison.Ordinal).Replace("S", "\\u017F", StringComparison.Ordinal));

    private static Shape Pin(string schema, string wire) =>
        new()
        {
            Schema = schema,
            Wire = wire
        };

    /// <summary>A parameter schema as the snapshot stores it, and the <c>parameters</c> the adapter sends (or <see cref="Throws" />).</summary>
    private sealed class Shape
    {
        public required string Schema { get; init; }

        public required string Wire { get; init; }
    }
}
