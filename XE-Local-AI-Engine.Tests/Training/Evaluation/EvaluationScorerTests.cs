namespace XE_Local_AI_Engine.Tests.Training.Evaluation;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The scorer matrix. Every verdict here is reproducible from the persisted sample and the persisted response,
///     which is what lets a comparison report be recomputed from storage rather than trusted.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class EvaluationScorerTests
{
    private const string WeatherSchema =
        """{"type":"object","properties":{"city":{"type":"string"},"days":{"type":"integer"}},"required":["city"]}""";

    [Test]
    public void Score_WhenTheCallMatches_Passes()
    {
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin","days":3}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"city":"Berlin","days":3}"""
            }
        ]);

        AssertEx.True(entry.Passed, "A matching call is the passing case.");
        AssertEx.Equal("deterministic", entry.ScoredBy, "v1 writes only the deterministic provenance; 'judge' is reserved.");
        AssertEx.Null(entry.Reason);
    }

    [Test]
    public void Score_IgnoresArgumentOrder()
    {
        // Property order is formatting, not meaning: the same call with its keys the other way round must still pass.
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin","days":3}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"days":3,"city":"Berlin"}"""
            }
        ]);

        AssertEx.True(entry.Passed, "Argument order is not meaning.");
    }

    [Test]
    [Arguments("""{"TYPE":"object","PROPERTIES":{"city":{"type":"string"}},"REQUIRED":["city"]}""", "{}", false)]
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}},"required":[],"Required":["city"]}""", "{}", false)]
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}},"Properties":{"days":{"type":"integer"}}}""", """{"city":"Berlin"}""", false)]
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}},"requıred":["city"]}""", "{}", true)]
    // Blank and unparseable: the open-object fallback, which offers no argument at all.
    [Arguments("", "{}", true)]
    [Arguments("", """{"city":"Berlin"}""", false)]
    [Arguments("{not json", "{}", true)]
    [Arguments("{not json", """{"city":"Berlin"}""", false)]
    // Default-filled: absent properties is sent as {} and absent additionalProperties as false.
    [Arguments("""{"type":"object","required":["city"]}""", """{"city":"Berlin"}""", false)]
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}},"additionalProperties":null}""", """{"city":"Berlin","days":3}""", false)]
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}},"additionalProperties":true}""", """{"city":"Berlin","days":3}""", true)]
    // A null property map is dropped from the wire; additionalProperties false still closes the object.
    [Arguments("""{"type":"object","properties":null,"additionalProperties":false}""", """{"city":"Berlin"}""", false)]
    [Arguments("""{"type":"object","properties":null,"additionalProperties":false}""", "{}", true)]
    [Arguments("""{"type":"object","properties":null,"additionalProperties":true}""", """{"city":"Berlin"}""", true)]
    // patternProperties declares the keys it matches, also beside the default-filled empty map.
    [Arguments("""{"type":"object","patternProperties":{"^x_":{"type":"string"}}}""", """{"x_city":"Berlin"}""", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x_":{"type":"string"}}}""", """{"city":"Berlin"}""", false)]
    [Arguments("""{"type":"object","properties":null,"patternProperties":{"^x_":{}},"additionalProperties":false}""", """{"x_city":"Berlin"}""", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x_":{}},"additionalProperties":true}""", """{"city":"Berlin"}""", true)]
    // Patterns are ECMA-262: \d is ASCII, so an Arabic-Indic digit (escaped on the wire) is not a digit.
    [Arguments("""{"type":"object","patternProperties":{"^x_\\d+$":{}}}""", """{"x_12":"Berlin"}""", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x_\\d+$":{}}}""", """{"x_١٢":"Berlin"}""", false)]
    // A repeated key or a lone surrogate escape is a failed call, never a scorer crash.
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}}}""", """{"city":"Berlin","city":"Paris"}""", false)]
    [Arguments("""{"type":"object","properties":{"days":{"type":"integer"}}}""", """{"days":"\uD800"}""", false)]
    [Arguments("""{"type":"object","properties":{"city":{"type":"string"}}}""", """{"city":"\uD800"}""", false)]
    public void Score_ValidatesArgumentsAgainstTheSchemaAsTheAdapterSendsIt(string schema, string arguments, bool passes)
    {
        // Keyword spelling, duplicates and defaults resolve as in EvaluationToolSchemaShapeWireTests; a look-alike is no keyword there.
        var expectation = new EvaluationExpectation
        {
            ToolName = "get_weather",
            ArgumentsJson = arguments,
            ParameterSchema = schema
        };
        var entry = ScoreCalls(SampleId, "tool-call", expectation,
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = arguments
            }
        ]);

        AssertEx.Equal(passes, entry.Passed, entry.Reason ?? "passed");
    }

    [Test]
    public void ArgumentsMatch_ComparesNumbersByValueAndArraysByOrder()
    {
        // 3 and 3.0 are the same value; a reordered array is a different call. (Whether an `integer`-typed property
        // may be written as 3.0 at all is the schema layer's question, not this one's.)
        AssertEx.True(EvaluationScorer.ArgumentsMatch("""{"days":3}""", """{"days":3.0}"""), "Numeric formatting is not meaning.");
        AssertEx.False(EvaluationScorer.ArgumentsMatch("""{"cities":["a","b"]}""", """{"cities":["b","a"]}"""), "Array order is meaning.");
        AssertEx.False(EvaluationScorer.ArgumentsMatch("""{"city":"Berlin"}""", """{"city":"Berlin","days":3}"""),
            "An extra argument makes it a different call.");
        AssertEx.False(EvaluationScorer.ArgumentsMatch("not json", "{}"), "An unreadable expectation cannot match anything.");
    }

    [Test]
    public void Score_WhenTheToolNameDiffers_Fails()
    {
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_time",
                ArgumentsJson = """{"city":"Berlin"}"""
            }
        ]);

        AssertEx.False(entry.Passed);
        AssertEx.True(entry.Reason!.Contains("get_time", StringComparison.Ordinal), "The verdict names what the model actually called.");
    }

    [Test]
    public void Score_WhenTheArgumentValuesDiffer_Fails()
    {
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"city":"Paris"}"""
            }
        ]);

        AssertEx.False(entry.Passed, "Same tool, different argument value, is a different call.");
    }

    [Test]
    public void Score_WhenTheArgumentsViolateTheSnapshottedSchema_Fails()
    {
        // The required property is missing — caught by the same validator the generation pipeline's argument layer
        // uses, so "valid arguments" means one thing across the module.
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"days":3}"""
            }
        ]);

        AssertEx.False(entry.Passed);
    }

    [Test]
    public void Score_WhenTheModelMakesNoCall_Fails()
    {
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""), []);

        AssertEx.False(entry.Passed);
        AssertEx.True(entry.Reason!.Contains("no tool call", StringComparison.Ordinal));
    }

    [Test]
    public void Score_OnANoToolSample_PassesOnlyWhenNothingIsCalledAndSomethingIsAnswered()
    {
        var expectation = NoTool();

        var answered = EvaluationScorer.Score(SampleId, "no-tool", expectation, [], "It is sunny in Berlin.", ChatFinishReason.Stop);
        AssertEx.True(answered.Passed, "A no-tool sample passes by the model answering without calling anything.");
        AssertEx.Equal(EvaluationScorer.Version, answered.ScorerVersion, "Every verdict carries the rules it was reached under.");

        var extra = ScoreCalls(SampleId, "no-tool", expectation, [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = "{}"
            }
        ]);
        AssertEx.False(extra.Passed, "An unnecessary tool call on a no-tool sample is the failure that kind exists to catch.");
        AssertEx.True(extra.Reason!.Contains("get_weather", StringComparison.Ordinal));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  \n ")]
    [Arguments("<think>The user wants weather, but I will just stop.</think>")]
    [Arguments("  <THINK>reasoning</Think>  \n")]
    [Arguments("<think>reasoning that was never closed")]
    public void Score_OnANoToolSample_WithNoAnswerText_FailsAsNoAnswer(string? text)
    {
        var entry = EvaluationScorer.Score(SampleId, "no-tool", NoTool(), [], text, ChatFinishReason.Stop);

        AssertEx.False(entry.Passed, "Not calling a tool is only half of a no-tool answer.");
        AssertEx.Equal(EvaluationScorer.NoAnswerReason, entry.Reason);
        AssertEx.Equal(EvaluationScorer.Version, entry.ScorerVersion);
    }

    [Test]
    public void Error_IsAttemptedNotPassed_AndOnlyErrorIsErrored()
    {
        var errored = EvaluationScorer.Error(SampleId, "no-tool", "provider down");
        var failed = EvaluationScorer.Fail(SampleId, "no-tool", "wrong");

        AssertEx.True(errored.Errored);
        AssertEx.False(errored.Passed);
        AssertEx.Equal("provider down", errored.Reason);
        AssertEx.Equal(expected: 3, errored.ScorerVersion, "Version 3 is the first whose provider failures are errored entries.");
        AssertEx.False(failed.Errored, "A model mistake is a judged verdict.");
    }

    [Test]
    public void Score_OnANoToolSample_AnswerAfterAThinkBlock_Passes()
    {
        var entry = EvaluationScorer.Score(SampleId, "no-tool", NoTool(), [], "<think>no tool needed</think>\nParis is the capital.", finishReason: null);

        AssertEx.True(entry.Passed, "Text after the reasoning block is the answer.");
    }

    [Test]
    public void Score_WhenTheOutputBudgetRanOutBeforeAnything_SaysSo()
    {
        var noTool = EvaluationScorer.Score(SampleId, "no-tool", NoTool(), [], "<think>still thinking", ChatFinishReason.Length);
        var toolCall = EvaluationScorer.Score(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""), [], answerText: null, ChatFinishReason.Length);

        AssertEx.False(noTool.Passed);
        AssertEx.Equal(EvaluationScorer.OutOfBudgetReason, noTool.Reason);
        AssertEx.False(toolCall.Passed);
        AssertEx.Equal(EvaluationScorer.OutOfBudgetReason, toolCall.Reason, "A truncated reply is not a model that chose not to call.");
    }

    [Test]
    [Arguments("Paris.", true)]
    [Arguments("<think>a</think>Paris.", true)]
    [Arguments("<think>a</think>\n<THINK>b</Think>\nParis.", true)]
    [Arguments("<think>a</think><think>b</think>  ", false)]
    [Arguments("the user wants weather</think>\nParis.", true)]
    [Arguments("the user wants weather</think> \n", false)]
    [Arguments("the user wants weather</think><think>more</think>Paris.", true)]
    [Arguments("<think>never closed", false)]
    [Arguments("<think>a</think>\n<think>never closed", false)]
    [Arguments(" \n\t ", false)]
    public void HasAnswer_ConsumesEveryLeadingReasoningBlock(string text, bool expected)
    {
        AssertEx.Equal(expected, EvaluationScorer.HasAnswer(text), text);
    }

    [Test]
    public void Score_WhenTheBudgetRanOutAfterAnAnswer_ScoresTheAnswer()
    {
        var entry = EvaluationScorer.Score(SampleId, "no-tool", NoTool(), [], "A long but present answer", ChatFinishReason.Length);
        var call = EvaluationScorer.Score(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"city":"Berlin"}"""
            }
        ], answerText: null, ChatFinishReason.Length);

        AssertEx.True(entry.Passed, "An answer that was cut short is still an answer for a no-tool sample.");
        AssertEx.True(call.Passed, "A cut-off reply that made the expected call is judged on the call.");
    }

    [Test]
    public void Score_WhenTheModelMakesExtraCalls_Fails()
    {
        var entry = ScoreCalls(SampleId, "tool-call", Expected("""{"city":"Berlin"}"""),
        [
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"city":"Berlin"}"""
            },
            new EvaluationToolCall
            {
                ToolName = "get_weather",
                ArgumentsJson = """{"city":"Paris"}"""
            }
        ]);

        AssertEx.False(entry.Passed, "One expected call means exactly one call.");
    }

    [Test]
    public void ReadExpectation_TakesTheToolPartAndItsSnapshottedSchema()
    {
        var content = new TrainingSampleContentV1
        {
            SystemInstructions = "be helpful",
            Parts =
            [
                new TrainingSamplePartV1("user", 0, "weather in Berlin?"),
                new TrainingSamplePartV1("tool", 1, ToolCallId: "generated-1", ToolName: "get_weather", Arguments: """{"city":"Berlin"}""")
            ]
        };

        var expectation = EvaluationScorer.ReadExpectation(content, [Snapshot()]);

        AssertEx.Equal("get_weather", expectation.ToolName!);
        AssertEx.Equal(WeatherSchema, expectation.ParameterSchema!);
        AssertEx.Equal("weather in Berlin?", EvaluationScorer.ReadUserPrompt(content)!);
    }

    [Test]
    public void MultiCallSample_IsADeterministicFailure_NotScoredByItsFirstCall()
    {
        var content = new TrainingSampleContentV1
        {
            Parts =
            [
                new TrainingSamplePartV1("user", 0, "weather in Berlin and Paris?"),
                new TrainingSamplePartV1("tool", 1, ToolCallId: "generated-1", ToolName: "get_weather", Arguments: """{"city":"Berlin"}"""),
                new TrainingSamplePartV1("tool", 2, ToolCallId: "generated-2", ToolName: "get_weather", Arguments: """{"city":"Paris"}""")
            ]
        };

        var rejection = AssertEx.NotNull(EvaluationScorer.RejectMultiCall(SampleId, "tool-call", content),
            "A sample the scorer cannot grade must produce a verdict that says so.");

        AssertEx.False(rejection.Passed);
        AssertEx.Equal(TrainingSampleParts.MultiCallUnsupportedReason, rejection.Reason!);
        AssertEx.Equal(EvaluationScorer.Deterministic, rejection.ScoredBy);

        // The silent behavior it replaces: the expectation would have been the FIRST call, with the second dropped.
        AssertEx.Equal("get_weather", EvaluationScorer.ReadExpectation(content, [Snapshot()]).ToolName!);
    }

    [Test]
    public void SingleCallSample_IsNotRejected()
    {
        var content = new TrainingSampleContentV1
        {
            Parts =
            [
                new TrainingSamplePartV1("user", 0, "weather in Berlin?"),
                new TrainingSamplePartV1("tool", 1, ToolCallId: "generated-1", ToolName: "get_weather", Arguments: """{"city":"Berlin"}"""),
                // A tool part with no tool name is a result echo, not a second call.
                new TrainingSamplePartV1("tool", 2, Result: "sunny")
            ]
        };

        AssertEx.Null(EvaluationScorer.RejectMultiCall(SampleId, "tool-call", content), "One call is exactly what v1 samples demonstrate.");
    }

    [Test]
    public void ReadExpectation_WithNoToolPart_ExpectsNoCall()
    {
        // Decided structurally, not from the kind label: an operator is free to name a no-tool kind anything, but the
        // frozen trajectory cannot lie about what it demonstrates.
        var content = new TrainingSampleContentV1
        {
            Parts =
            [
                new TrainingSamplePartV1("user", 0, "hello"),
                new TrainingSamplePartV1("text", 1, "hi there")
            ]
        };

        AssertEx.Null(EvaluationScorer.ReadExpectation(content, [Snapshot()]).ToolName);
    }

    private static Guid SampleId => new("6f9619ff-8b86-d011-b42d-00c04fc964ff");

    /// <summary>A response that made tool calls: no answer text, finished to call tools.</summary>
    private static TrainingEvaluationResultEntry ScoreCalls(Guid sampleId, string kind, EvaluationExpectation expectation, IReadOnlyList<EvaluationToolCall> calls) =>
        EvaluationScorer.Score(sampleId, kind, expectation, calls, answerText: null, ChatFinishReason.ToolCalls);

    private static EvaluationExpectation NoTool() =>
        new()
        {
            ToolName = null,
            ArgumentsJson = null,
            ParameterSchema = null
        };

    private static EvaluationExpectation Expected(string argumentsJson) =>
        new()
        {
            ToolName = "get_weather",
            ArgumentsJson = argumentsJson,
            ParameterSchema = WeatherSchema
        };

    private static DatasetToolSnapshotV1 Snapshot() =>
        new("get_weather", "Looks up the weather.", WeatherSchema, RequiresApproval: false, ToolCategory.ReadLocal);
}
