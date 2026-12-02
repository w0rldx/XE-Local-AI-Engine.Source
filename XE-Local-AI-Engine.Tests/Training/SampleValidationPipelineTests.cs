namespace XE_Local_AI_Engine.Tests.Training;

using System.Text.Json;
using Microsoft.Extensions.AI;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class SampleValidationPipelineTests
{
    private const string ToolSchema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""";

    private const string FenceSeed = "dataset-fence-seed";

    private const string ToolRecord =
        """{"userMessage":"read the readme","assistantText":"FIRST-TURN-GUESS","toolName":"read_file","toolArgumentsJson":"{\"path\":\"README.md\"}"}""";

    private static readonly IChatClient Teacher = Substitute.For<IChatClient>();

    private static readonly JsonElement RecordSchema = JsonDocument.Parse("""
                                                                          {
                                                                            "type": "object",
                                                                            "properties": {
                                                                              "userMessage": { "type": "string" },
                                                                              "assistantText": { "type": "string" },
                                                                              "toolName": { "type": "string" },
                                                                              "toolArgumentsJson": { "type": "string" }
                                                                            },
                                                                            "required": ["userMessage", "assistantText"]
                                                                          }
                                                                          """).RootElement.Clone();

    [Test]
    public async Task ValidateAfter_SchemaInvalidTurn_RecordedAsSampleFailure()
    {
        var pipeline = Create(out _);

        // "userMessage" is missing — the ORIGINAL schema requires it, so the turn cannot become a sample.
        var outcome = await pipeline.ValidateAsync("""prose then {"assistantText":"there"} trailing""", Context());

        AssertEx.False(outcome.Accepted, "A record that fails the original schema is a rejection, not a sample.");
        AssertEx.NotNullOrEmpty(outcome.RejectionReason);
        var layer = outcome.Validation.Layers.Single();
        AssertEx.Equal("record-schema", layer.Layer);
        AssertEx.False(layer.Passed, "The failing layer's outcome is persisted, not swallowed.");
    }

    [Test]
    public async Task ValidateAfter_UnparseableCompletion_IsRecordedNeverThrown()
    {
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync("the model refused to answer", Context());

        AssertEx.False(outcome.Accepted);
        AssertEx.Contains(outcome.Validation.Layers, layer => layer.Layer == "record-schema" && !layer.Passed);
    }

    [Test]
    public async Task ValidTurn_PersistsEveryLayerOutcomeAndKeepsTheRequestedLabel()
    {
        var pipeline = Create(out var executor);
        _ = executor.ExecuteAsync("read_file", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(new HeadlessToolOutcome
                    {
                        Kind = HeadlessToolOutcomeKind.Executed,
                        Result = "# Title",
                        Reason = "read-local"
                    });

        var outcome = await pipeline.ValidateAsync("""{"userMessage":"read the readme","assistantText":"done","toolName":"read_file","toolArgumentsJson":"{\"path\":\"README.md\"}"}""",
            Context());

        AssertEx.True(outcome.Accepted);
        AssertEx.True(outcome.Validation.Passed);
        AssertEx.Equal(TrainingSampleLabel.Good, outcome.Label);
        var layers = outcome.Validation.Layers.Select(layer => layer.Layer).ToArray();
        AssertEx.Contains(layers, "record-schema");
        AssertEx.Contains(layers, "tool-name");
        AssertEx.Contains(layers, "arguments");
        AssertEx.Contains(layers, "execution");
        AssertEx.Contains(layers, "critic");
        var parts = AssertEx.NotNull(outcome.Content).Parts;
        AssertEx.Contains(parts, part => part.Kind == "tool" && part.Result == "# Title");
    }

    [Test]
    public async Task SchemaValidTurnThatFailsALaterLayer_IsRetainedAsBadTrainingData()
    {
        var pipeline = Create(out var executor);
        _ = executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(new HeadlessToolOutcome
                    {
                        Kind = HeadlessToolOutcomeKind.ValidationOnly,
                        Result = null,
                        Reason = "not-read-local; no mock matched"
                    });

        var outcome = await pipeline.ValidateAsync("""{"userMessage":"read the readme","assistantText":"done","toolName":"read_file","toolArgumentsJson":"{\"path\":\"README.md\"}"}""",
            Context());

        AssertEx.True(outcome.Accepted, "Decision #9: a failed layer keeps the sample as negative data.");
        AssertEx.Equal(TrainingSampleLabel.Bad, outcome.Label);
        AssertEx.False(outcome.Validation.Passed);
        AssertEx.Contains(outcome.Validation.Layers, layer => layer.Layer == "execution" && !layer.Passed);
    }

    [Test]
    public async Task UnknownToolName_FailsTheResolutionLayer()
    {
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync("""{"userMessage":"hi","assistantText":"done","toolName":"delete_everything","toolArgumentsJson":"{}"}""",
            Context());

        AssertEx.True(outcome.Accepted);
        AssertEx.Equal(TrainingSampleLabel.Bad, outcome.Label);
        AssertEx.Contains(outcome.Validation.Layers, layer => layer.Layer == "tool-name" && !layer.Passed);

        // The stored sample keeps the call the reason names, so a reviewer never sees a Bad label with no call.
        var call = AssertEx.NotNull(outcome.Content).Parts.Single(part => part.Kind == "tool");
        AssertEx.Equal("delete_everything", call.ToolName);
        AssertEx.True(call.IsError == true, "An unresolvable call is stored as a failed call.");
    }

    [Test]
    [Arguments("")]
    [Arguments("None")]
    [Arguments("none")]
    [Arguments("None required")]
    [Arguments("no tool")]
    [Arguments("null")]
    public async Task NoToolSentinel_IsANoToolAnswer_NotAnUnknownTool(string sentinel)
    {
        // Live-found: constrained decoding forces a value for toolName (the adapter makes every property required), so a
        // small teacher writes "None" for a no-tool answer — that must read as no tool, not as an unresolvable tool name.
        var pipeline = Create(out var executor);

        var outcome = await pipeline.ValidateAsync($$"""{"userMessage":"How are you?","assistantText":"Fine, thanks.","toolName":"{{sentinel}}","toolArgumentsJson":""}""",
            Context());

        AssertEx.True(outcome.Accepted);
        AssertEx.Equal(TrainingSampleLabel.Good, outcome.Label);
        AssertEx.Contains(outcome.Validation.Layers, layer => layer.Layer == "tool-name" && layer.Passed);
        await executor.DidNotReceive().ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SingleCallIsTheSampleBoundary_AndAMultiCallTrajectoryIsRejected()
    {
        var pipeline = Create(out _);

        // What today's teacher record can express: exactly one call. The accepted sample must carry exactly one tool
        // part, which is what makes the boundary rule below hold for everything generation persists.
        var outcome = await pipeline.ValidateAsync("""{"userMessage":"read the readme","assistantText":"done","toolName":"read_file","toolArgumentsJson":"{\"path\":\"README.md\"}"}""",
            Context());

        AssertEx.True(outcome.Accepted);
        AssertEx.Equal(expected: 1, TrainingSampleParts.ToolCalls(AssertEx.NotNull(outcome.Content).Parts).Count);

        // TeacherSampleRecordV1 carries ONE toolName, so a second call appears only if that shape is widened; this rule
        // makes that a visible rejection rather than a sample the scorer grades by its first call.
        AssertEx.True(TrainingSampleParts.IsMultiCall([
                new TrainingSamplePartV1("user", 0, "do both"),
                new TrainingSamplePartV1("tool", 1, ToolName: "read_file", Arguments: "{}"),
                new TrainingSamplePartV1("tool", 2, ToolName: "read_file", Arguments: "{}")
            ]),
            "Two named tool parts are a multi-call trajectory.");
        AssertEx.False(TrainingSampleParts.IsMultiCall([
                new TrainingSamplePartV1("tool", 0, ToolName: "read_file", Arguments: "{}"),
                new TrainingSamplePartV1("tool", 1, Result: "ok")
            ]),
            "An unnamed tool part is a result echo, not a second call.");
    }

    [Test]
    public async Task ReasoningStyleCompletion_ThinkBlockProseAndFence_YieldsTheRecord()
    {
        // A reasoning teacher's answer can carry an inline think block and prose, both with braces of their own.
        const string completion = """
                                  <think>The user wants a {kind} example. Draft: {"userMessage": "draft"} no, better one below.</think>
                                  Here is the record you asked for (format: {json}):
                                  ```json
                                  {"userMessage":"Which river flows through Cairo?","assistantText":"The Nile flows through Cairo.","toolName":"","toolArgumentsJson":""}
                                  ```
                                  Let me know if you need {more}.
                                  """;
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync(completion, Context());

        AssertEx.True(outcome.Accepted, outcome.RejectionReason ?? "accepted");
        AssertEx.Equal("Which river flows through Cairo?", AssertEx.NotNull(outcome.Content).Parts[0].Content);
    }

    [Test]
    public async Task SchemaFailure_NamesThePropertiesTheRecordCarried()
    {
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync("""{"question":"q","answer":"a"}""", Context());

        AssertEx.False(outcome.Accepted);
        AssertEx.Contains(outcome.RejectionReason!, "userMessage");
        AssertEx.Contains(outcome.RejectionReason!, "The record carried: question, answer.");
    }

    [Test]
    [Arguments("Produce training example 11 of kind 'rivers'.")]
    [Arguments("  produce training example 15 of kind 'rivers'. It must demonstrate correct behaviour.")]
    public async Task UserTurnThatEchoesTheGenerationInstruction_IsRejected(string userMessage)
    {
        // A 7B teacher copied its own instruction in as the user turn and every layer reported passed.
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync(Record(userMessage), Context());

        AssertEx.False(outcome.Accepted);
        AssertEx.Equal("The user message repeats the generation instruction instead of posing a request.", outcome.RejectionReason!);
        AssertEx.Contains(outcome.Validation.Layers, layer => layer.ScoredBy == "critic:deterministic" && !layer.Passed);
    }

    [Test]
    public async Task UserTurnAboutProducingExamples_IsNotAnEcho()
    {
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync(Record("How do I produce training examples for my model?"), Context());

        AssertEx.True(outcome.Accepted);
    }

    [Test]
    public async Task DuplicateUserTurnWithinOneGeneration_IsRejected_AfterNormalisation()
    {
        // The same teacher produced "What is the capital of France?" seven times out of eight.
        var pipeline = Create(out _);
        var context = Context();

        var first = await pipeline.ValidateAsync(Record("What is the capital of France?"), context);
        var repeat = await pipeline.ValidateAsync(Record("  what is  the capital\nof FRANCE? "), context);
        var otherRun = await pipeline.ValidateAsync(Record("What is the capital of France?"), Context());

        AssertEx.True(first.Accepted);
        AssertEx.False(repeat.Accepted);
        AssertEx.Equal("The user message duplicates one already accepted in this generation with the same label.", repeat.RejectionReason!);
        AssertEx.True(otherRun.Accepted, "The duplicate check is scoped to one generation's set.");
    }

    [Test]
    public async Task SharedUserTurnAcrossLabels_IsAContrastivePair_AndADemotedSampleCountsUnderBad()
    {
        var pipeline = Create(out _);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var good = await pipeline.ValidateAsync(Record("Read the readme"), Context(TrainingSampleLabel.Good, seen));
        var bad = await pipeline.ValidateAsync(Record("Read the readme"), Context(TrainingSampleLabel.Bad, seen));

        AssertEx.True(good.Accepted);
        AssertEx.True(bad.Accepted, "A Good and a Bad sample may share one prompt.");

        // Requested Good but demoted to Bad by the tool-name layer: it must be keyed under the label it ends with.
        var demotedSeen = new HashSet<string>(StringComparer.Ordinal);
        var demoted = await pipeline.ValidateAsync("""{"userMessage":"Delete it","assistantText":"done","toolName":"delete_everything","toolArgumentsJson":"{}"}""",
            Context(TrainingSampleLabel.Good, demotedSeen));
        var laterBad = await pipeline.ValidateAsync(Record("Delete it"), Context(TrainingSampleLabel.Bad, demotedSeen));
        var laterGood = await pipeline.ValidateAsync(Record("Delete it"), Context(TrainingSampleLabel.Good, demotedSeen));

        AssertEx.Equal(TrainingSampleLabel.Bad, demoted.Label);
        AssertEx.False(laterBad.Accepted, "The demoted sample already holds the Bad slot for this prompt.");
        AssertEx.True(laterGood.Accepted, "The Good slot for this prompt is still free.");
    }

    [Test]
    [Arguments("""{"userMessage":"Use {curly} and \"quotes\" in JSON?","assistantText":"Yes."}""", "Use {curly} and \"quotes\" in JSON?")]
    [Arguments("""Here { is the record: {"userMessage":"Q after a stray brace?","assistantText":"A."}""", "Q after a stray brace?")]
    [Arguments("""<think>plan {draft}</think>{"userMessage":"What does </think> mean?","assistantText":"A tag."}""", "What does </think> mean?")]
    [Arguments("""draft {"userMessage":"Draft?","assistantText":"x"}</think>{"userMessage":"Final?","assistantText":"Y."}""", "Final?")]
    public async Task Extraction_EdgeCases_YieldTheRecordIntact(string completion, string expectedUserMessage)
    {
        // After an opened block, a literal closing tag inside the record survives; text before an orphan closing tag is reasoning.
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync(completion, Context());

        AssertEx.True(outcome.Accepted, outcome.RejectionReason ?? "accepted");
        AssertEx.Equal(expectedUserMessage, AssertEx.NotNull(outcome.Content).Parts[0].Content);
    }

    [Test]
    [Arguments("I cannot help with that.", "The completion contains no JSON object.")]
    [Arguments("<think>only thinking {\"userMessage\":\"draft\"}</think> and then nothing", "The completion contains no JSON object.")]
    [Arguments("""{"draft":{"userMessage":"What is 2+2?","assistantText":"5"},"final":""", "The completion's JSON record is incomplete.")]
    [Arguments("""Here is the record: {"userMessage":"Which river is longest?","assistantText":"The Ni""", "The completion's JSON record is incomplete.")]
    [Arguments("""<think>draft {"userMessage":"What is 2+2?","assistantText":"5"}""", SampleValidationPipeline.UnclosedReasoningReason)]
    [Arguments("""<think>a</think> <THINK>draft {"userMessage":"What is 2+2?","assistantText":"5"}""", SampleValidationPipeline.UnclosedReasoningReason)]
    // Before an orphan closing tag is reasoning (a template opened the block), so a draft there is never the record.
    [Arguments("""draft {"userMessage":"What is 2+2?","assistantText":"5"}</think>""", "The completion contains no JSON object.")]
    [Arguments("""{"userMessage":"What does </think> mean?","assistantText":"A closing tag."}""", "The completion contains no JSON object.")]
    // A repeated key is a malformed record, not a crash in the record validator's dictionary.
    [Arguments("""{"userMessage":"What is 2+2?","userMessage":"What is 3+3?","assistantText":"4"}""",
        "The completion is not valid JSON: Duplicate property 'userMessage' encountered during deserialization.")]
    // So is a second spelling of one field, which the record reader would otherwise bind in place of the checked one.
    [Arguments("""{"userMessage":"What is 2+2?","assistantText":"4","UserMessage":null}""",
        "The completion repeats the field 'UserMessage' under another spelling.")]
    [Arguments("""{"TOOLNAME":"read_file","userMessage":"read the readme","assistantText":"done","toolName":"none"}""",
        "The completion repeats the field 'toolName' under another spelling.")]
    // A lone surrogate escape in a field name throws where the repeated-key check unescapes it; malformed, not a crash.
    [Arguments("""{"userMessage":"What is 2+2?","assistantText":"4","\uD800":1}""",
        "The completion is not valid JSON: a string or name in it is not valid text (a lone surrogate escape).")]
    public async Task Extraction_WithoutARecord_IsRejectedWithAReason(string completion, string expectedReason)
    {
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync(completion, Context());

        AssertEx.False(outcome.Accepted);
        AssertEx.Equal(expectedReason, outcome.RejectionReason!);
    }

    [Test]
    public async Task Record_BindsOnlyTheFieldSpellingsItsSchemaChecked()
    {
        // ToolName is not the schema's toolName: an extra field the schema never type-checked, so it names no call.
        var pipeline = Create(out var executor);

        var outcome = await pipeline.ValidateAsync("""{"userMessage":"How are you?","assistantText":"Fine, thanks.","ToolName":"read_file"}""", Context());

        AssertEx.True(outcome.Accepted, outcome.RejectionReason ?? "accepted");
        AssertEx.False(AssertEx.NotNull(outcome.Content).Parts.Any(static part => part.Kind == "tool"), "a no-tool record has no tool part");
        await executor.DidNotReceive().ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ToolSample_AnswerTurnReadsTheFencedStoredResult_AndItsAnswerIsTheStoredText()
    {
        var pipeline = Create(out var executor, out var runner);
        _ = executor.ExecuteAsync("read_file", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Executed("# Title"));
        StructuredAgentRequest? turn = null;
        IChatClient? client = null;
        _ = runner.RunAsync(Arg.Do<IChatClient>(value => client = value), Arg.Do<StructuredAgentRequest>(value => turn = value), Arg.Any<CancellationToken>())
                  .Returns(Answered("""{"assistantText":"The readme is titled Title."}"""));

        var outcome = await pipeline.ValidateAsync(ToolRecord, Context());

        AssertEx.True(outcome.Accepted, outcome.RejectionReason ?? "accepted");
        AssertEx.Equal(TrainingSampleLabel.Good, outcome.Label);
        var request = AssertEx.NotNull(turn, "a tool sample with a result gets an answer turn");
        AssertEx.True(ReferenceEquals(Teacher, client), "the answer turn goes to the run's teacher");
        AssertEx.Equal("teacher.gguf", request.ModelName);
        AssertEx.Equal("42", request.Seed, "the sample's own seed, unchanged, and one the runner sends");
        AssertEx.Equal(0.4f, request.Temperature);
        AssertEx.Equal(TeacherOutputMode.ValidateAfter, request.OutputMode);
        AssertEx.Contains(request.SystemInstructions, "produce examples");
        AssertEx.Equal("assistantText", request.ResponseSchema.GetProperty("required")[0].GetString());
        AssertEx.Contains(request.UserPrompt, "read the readme");
        AssertEx.Contains(request.UserPrompt, """Tool call: read_file with arguments {"path":"README.md"}""");
        AssertEx.Contains(request.UserPrompt, UntrustedContentFraming.WrapDocument("# Title", [new("tool", "read_file")], FenceSeed));
        AssertEx.False(request.UserPrompt.Contains("FIRST-TURN-GUESS", StringComparison.Ordinal), "the first answer never reaches the answer turn");

        var parts = AssertEx.NotNull(outcome.Content).Parts;
        AssertEx.Equal("user,tool,text", string.Join(',', parts.Select(static part => part.Kind)));
        AssertEx.Equal("# Title", parts[1].Result, "the stored result stays raw; only the model input is fenced");
        AssertEx.Equal("The readme is titled Title.", parts[2].Content);
        AssertEx.Contains(outcome.Validation.Layers, static layer => layer.Layer == "answer" && layer.Passed && layer.ScoredBy == "answer:teacher");
    }

    [Test]
    [Arguments(HeadlessToolOutcomeKind.ValidationOnly, "# Title", "{\\\"path\\\":\\\"README.md\\\"}", "Good")]
    [Arguments(HeadlessToolOutcomeKind.Failed, "# Title", "{\\\"path\\\":\\\"README.md\\\"}", "Good")]
    [Arguments(HeadlessToolOutcomeKind.Executed, "# Title", "{}", "Good")]
    [Arguments(HeadlessToolOutcomeKind.Mocked, "# Title", "{\\\"path\\\":\\\"README.md\\\"}", "Bad")]
    public async Task ToolSample_WithoutAUsableResultOrWithABadTarget_KeepsItsPartsWithoutAnAnswerTurn(HeadlessToolOutcomeKind kind,
        string result,
        string arguments,
        string requestedLabel)
    {
        var pipeline = Create(out var executor, out var runner);
        _ = executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(new HeadlessToolOutcome
                    {
                        Kind = kind,
                        Result = result,
                        Reason = "test"
                    });

        var outcome = await pipeline.ValidateAsync(
            $$"""{"userMessage":"read the readme","assistantText":"FIRST-TURN-GUESS","toolName":"read_file","toolArgumentsJson":"{{arguments}}"}""",
            Context(Enum.Parse<TrainingSampleLabel>(requestedLabel), new HashSet<string>(StringComparer.Ordinal)));

        AssertEx.True(outcome.Accepted, outcome.RejectionReason ?? "accepted");
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        AssertEx.Equal("FIRST-TURN-GUESS", AssertEx.NotNull(outcome.Content).Parts[^1].Content);
        AssertEx.False(outcome.Validation.Layers.Any(static layer => layer.Layer == "answer"), "no answer layer when no answer turn ran");
    }

    [Test]
    [Arguments(HeadlessToolOutcomeKind.Executed, "  ", "Good")]
    [Arguments(HeadlessToolOutcomeKind.Executed, "", "Good")]
    [Arguments(HeadlessToolOutcomeKind.Mocked, "\n", "Good")]
    [Arguments(HeadlessToolOutcomeKind.Mocked, " ", "Bad")]
    public async Task ToolSample_ThatRanButReturnedABlankResult_IsRejected_NeverKeptWithTheFirstAnswer(HeadlessToolOutcomeKind kind,
        string result,
        string requestedLabel)
    {
        var pipeline = Create(out var executor, out var runner);
        _ = executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(new HeadlessToolOutcome
                    {
                        Kind = kind,
                        Result = result,
                        Reason = "test"
                    });
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var outcome = await pipeline.ValidateAsync(ToolRecord, Context(Enum.Parse<TrainingSampleLabel>(requestedLabel), seen));

        AssertEx.False(outcome.Accepted, "a blank result leaves only the first-turn guess to supervise");
        AssertEx.Null(outcome.Content);
        AssertEx.Equal("The tool call ran but returned no result, so no answer can be grounded in it.", outcome.RejectionReason!);
        AssertEx.Contains(outcome.Validation.Layers, static layer => layer.Layer == "answer" && !layer.Passed && layer.ScoredBy == "answer:result");
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        AssertEx.Empty(seen, "rejected before dedup, so the prompt's key stays free");
    }

    [Test]
    public async Task NoToolSample_HasNoAnswerTurn()
    {
        var pipeline = Create(out _, out var runner);

        var outcome = await pipeline.ValidateAsync(Record("What is the capital of France?"), Context());

        AssertEx.True(outcome.Accepted);
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        AssertEx.Equal("Paris.", AssertEx.NotNull(outcome.Content).Parts[^1].Content);
    }

    [Test]
    public async Task ToolSample_WhosePromptKeyIsTaken_IsRejectedAsADuplicate_BeforeTheAnswerTurnAndTheCritic()
    {
        var pipeline = Create(out _, out var runner);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        _ = await pipeline.ValidateAsync(ToolRecord, Context(TrainingSampleLabel.Good, seen));
        runner.ClearReceivedCalls();

        // The critic here would fail the sample: judged after the skipped answer turn, it kept the first-turn guess as Bad.
        var repeat = await pipeline.ValidateAsync(ToolRecord, Context(TrainingSampleLabel.Good, seen, Substitute.For<IChatClient>()));

        AssertEx.False(repeat.Accepted);
        AssertEx.Null(repeat.Content);
        AssertEx.Equal("The user message duplicates one already accepted in this generation with the same label.", repeat.RejectionReason!);
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        AssertEx.Equal(1, seen.Count, "no Bad key is taken for the duplicate");
    }

    [Test]
    [Arguments("""{"type":"object","PROPERTIES":{"path":{"type":"string"}},"REQUIRED":["path"]}""")]
    [Arguments("""{"type":"object","properties":{"path":{"type":"string"}},"required":[],"Required":["path"]}""")]
    public async Task ArgumentLayer_ValidatesAgainstTheSchemaAsTheAdapterSendsIt(string schema)
    {
        var pipeline = Create(out _);

        var outcome = await pipeline.ValidateAsync(
            """{"userMessage":"read the readme","assistantText":"done","toolName":"read_file","toolArgumentsJson":"{}"}""",
            Context(TrainingSampleLabel.Good, new HashSet<string>(StringComparer.Ordinal), toolSchema: schema));

        AssertEx.Equal(TrainingSampleLabel.Bad, outcome.Label, "the wire requires 'path', so an empty argument object is no valid call");
        AssertEx.Contains(outcome.Validation.Layers, static layer => layer.Layer == "arguments" && !layer.Passed);
    }

    [Test]
    // Blank and unparseable: the open-object fallback, which offers no argument at all.
    [Arguments("", "{}", true)]
    [Arguments("", """{"path":"README.md"}""", false)]
    [Arguments("{not json", "{}", true)]
    [Arguments("{not json", """{"path":"README.md"}""", false)]
    // Default-filled: absent properties is sent as {} with additionalProperties false, so 'path' is no offered argument.
    [Arguments("""{"type":"object","required":["path"]}""", """{"path":"README.md"}""", false)]
    // A null property map is dropped from the wire; additionalProperties false still closes the object.
    [Arguments("""{"type":"object","properties":null,"additionalProperties":false}""", """{"path":"README.md"}""", false)]
    [Arguments("""{"type":"object","properties":null,"additionalProperties":false}""", "{}", true)]
    [Arguments("""{"type":"object","properties":{},"additionalProperties":false}""", """{"path":"README.md"}""", false)]
    [Arguments("""{"type":"object","properties":null,"additionalProperties":true}""", """{"path":"README.md"}""", true)]
    // patternProperties declares the keys it matches, also beside the default-filled empty map.
    [Arguments("""{"type":"object","patternProperties":{"^x_":{"type":"string"}}}""", """{"x_path":"README.md"}""", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x_":{"type":"string"}}}""", """{"path":"README.md"}""", false)]
    [Arguments("""{"type":"object","properties":null,"patternProperties":{"^x_":{}},"additionalProperties":false}""", """{"x_path":"README.md"}""", true)]
    [Arguments("""{"type":"object","properties":{"path":{"type":"string"}},"patternProperties":{"^x_":{}}}""", """{"path":"README.md","x_lines":3}""", true)]
    [Arguments("""{"type":"object","patternProperties":{"^x_":{}},"additionalProperties":true}""", """{"path":"README.md"}""", true)]
    public async Task ArgumentLayer_AgainstAFallbackOrDefaultFilledSchema_JudgesAsTheEvaluationWireDoes(string schema, string arguments, bool passes)
    {
        var pipeline = Create(out _);
        var record = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["userMessage"] = "read the readme",
            ["assistantText"] = "done",
            ["toolName"] = "read_file",
            ["toolArgumentsJson"] = arguments
        });

        var outcome = await pipeline.ValidateAsync(record, Context(TrainingSampleLabel.Good, new HashSet<string>(StringComparer.Ordinal), toolSchema: schema));

        var layer = outcome.Validation.Layers.Single(static layer => layer.Layer == "arguments");
        AssertEx.Equal(passes, layer.Passed, layer.Reason ?? "passed");
    }

    [Test]
    // A repeated key: the parse refuses it, so the argument layer fails instead of the validator's dictionary throwing.
    [Arguments("""{"type":"object","properties":{"path":{"type":"string"}}}""", """{"path":"README.md","path":"LICENSE"}""",
        "Duplicate property 'path'")]
    // A lone surrogate escape in a value or a key is no text: the parse refuses it before any read could throw.
    [Arguments("""{"type":"object","properties":{"lines":{"type":"integer"}}}""", """{"lines":"\uD800"}""",
        "could not be validated: a string or name in it is not valid text (a lone surrogate escape).")]
    [Arguments("""{"type":"object","properties":{"path":{"type":"string"}}}""", """{"\uD800":"README.md"}""",
        "could not be validated: a string or name in it is not valid text (a lone surrogate escape).")]
    public async Task MalformedArguments_MakeTheSampleBad_NotTheGenerationFail(string schema, string arguments, string expectedReason)
    {
        var pipeline = Create(out _);
        var record = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["userMessage"] = "read the readme",
            ["assistantText"] = "done",
            ["toolName"] = "read_file",
            ["toolArgumentsJson"] = arguments
        });

        var outcome = await pipeline.ValidateAsync(record, Context(TrainingSampleLabel.Good, new HashSet<string>(StringComparer.Ordinal), toolSchema: schema));

        AssertEx.Equal(TrainingSampleLabel.Bad, outcome.Label);
        var layer = outcome.Validation.Layers.Single(static layer => layer.Layer == "arguments");
        AssertEx.False(layer.Passed);
        AssertEx.Contains(layer.Reason, expectedReason);
    }

    [Test]
    [Arguments("""{"verdict":"\uD800"}""")]
    // Two verdicts contradict each other; the last one is no more the critic's answer than the first.
    [Arguments("""{"verdict":"bad","verdict":"good"}""")]
    public async Task Critic_WhoseVerdictIsUnreadableOrRepeated_FailsClosed(string verdict)
    {
        var pipeline = Create(out _, out var runner);
        var critic = Substitute.For<IChatClient>();
        _ = runner.RunAsync(critic, Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(Answered(verdict));

        var outcome = await pipeline.ValidateAsync(ToolRecord, Context(TrainingSampleLabel.Good, new HashSet<string>(StringComparer.Ordinal), critic));

        AssertEx.Equal(TrainingSampleLabel.Bad, outcome.Label);
        AssertEx.Contains(outcome.Validation.Layers, static layer => layer.Layer == "critic" && !layer.Passed);
    }

    [Test]
    [Arguments(false, "", "The answer turn after the tool result failed: The teacher did not answer within 120 seconds.")]
    // A lone surrogate escape is no text, so the answer turn fails instead of the whole generation.
    [Arguments(true, """{"assistantText":"\uD800"}""",
        "The answer turn after the tool result failed: its answer could not be read: a string or name in it is not valid text (a lone surrogate escape).")]
    [Arguments(true, """{"assistantText":"The result says \uDC00 Title."}""",
        "The answer turn after the tool result failed: its answer could not be read: a string or name in it is not valid text (a lone surrogate escape).")]
    // Two answers contradict each other; neither is the grounded one.
    [Arguments(true, """{"assistantText":"The result says Title.","assistantText":"An ungrounded guess."}""",
        "The answer turn after the tool result failed: its answer could not be read: Duplicate property 'assistantText' encountered during deserialization.")]
    [Arguments(true, """{"assistantText":"   "}""", "The answer turn after the tool result failed: it returned no assistantText.")]
    [Arguments(true, "no json at all", "The answer turn after the tool result failed: it returned no assistantText.")]
    [Arguments(true, """<think>draft {"assistantText":"An ungrounded guess."}""", "The answer turn after the tool result failed: it returned no assistantText.")]
    [Arguments(true, "<think>only reasoning</think>", "The answer turn after the tool result failed: it returned no assistantText.")]
    [Arguments(true, """{"assistantText":"An ungrounded guess."}</think>""", "The answer turn after the tool result failed: it returned no assistantText.")]
    // An assistantText that is only reasoning, by the rule evaluation scores answers with.
    [Arguments(true, """{"assistantText":"<think>The result says Title.</think>"}""", "The answer turn after the tool result failed: it returned no assistantText.")]
    [Arguments(true, """{"assistantText":"The result says Title.</think>"}""", "The answer turn after the tool result failed: it returned no assistantText.")]
    [Arguments(true, """{"assistantText":"<think>The result says Title."}""", "The answer turn after the tool result failed: it returned no assistantText.")]
    public async Task ToolSample_WhoseAnswerTurnFails_IsRejected_NotKeptAsBad(bool success, string text, string expectedReason)
    {
        var pipeline = Create(out _, out var runner);
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(new StructuredAgentResult
                  {
                      Success = success,
                      Text = text,
                      FailureReason = success ? null : "The teacher did not answer within 120 seconds."
                  });
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var outcome = await pipeline.ValidateAsync(ToolRecord, Context(TrainingSampleLabel.Good, seen));

        AssertEx.False(outcome.Accepted, "a Bad sample would count as accepted and take the prompt's dedup key");
        AssertEx.Null(outcome.Content);
        AssertEx.Equal(expectedReason, outcome.RejectionReason!);
        AssertEx.Contains(outcome.Validation.Layers, layer => layer.Layer == "answer" && !layer.Passed && layer.Reason == expectedReason);
        AssertEx.Empty(seen, "a rejected sample leaves the prompt's key free");
    }

    [Test]
    public async Task ToolSample_CallerCancelDuringTheAnswerTurn_Propagates()
    {
        var pipeline = Create(out _, out var runner);
        using var cancellation = new CancellationTokenSource();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(async call =>
                  {
                      // The caller cancels mid-turn; only the token the pipeline handed over can carry that to the runner.
                      await cancellation.CancelAsync();
                      call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                      return Answered("""{"assistantText":"too late"}""");
                  });

        var thrown = await AssertEx.ThrowsAsync<OperationCanceledException>(() => pipeline.ValidateAsync(ToolRecord, Context(), cancellation.Token));

        AssertEx.Equal(cancellation.Token, thrown.CancellationToken);
    }

    [Test]
    public async Task Critic_JudgesTheStoredParts_WithTheResultFenced_NeverTheFirstAnswer()
    {
        var pipeline = Create(out var executor, out var runner);
        _ = executor.ExecuteAsync("read_file", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Executed("# Title"));
        var critic = Substitute.For<IChatClient>();
        StructuredAgentRequest? criticTurn = null;
        _ = runner.RunAsync(critic, Arg.Do<StructuredAgentRequest>(value => criticTurn = value), Arg.Any<CancellationToken>())
                  .Returns(Answered("""{"verdict":"good"}"""));

        var outcome = await pipeline.ValidateAsync(ToolRecord, Context(TrainingSampleLabel.Good, new HashSet<string>(StringComparer.Ordinal), critic));

        AssertEx.True(outcome.Accepted && outcome.Validation.Passed, outcome.RejectionReason ?? "accepted");
        var prompt = AssertEx.NotNull(criticTurn, "the critic ran").UserPrompt;
        var parts = AssertEx.NotNull(JsonSerializer.Deserialize<List<TrainingSamplePartV1>>(prompt, TrainingJson.Options));
        var stored = AssertEx.NotNull(outcome.Content).Parts;
        AssertEx.Equal(stored.Count, parts.Count);
        AssertEx.Equal(stored[1] with
            {
                Result = UntrustedContentFraming.WrapDocument("# Title", [new("tool", "read_file")], FenceSeed)
            },
            parts[1]);
        AssertEx.Equal(stored[2], parts[2]);
        AssertEx.Equal("Grounded answer.", parts[2].Content);
        AssertEx.False(prompt.Contains("FIRST-TURN-GUESS", StringComparison.Ordinal), "the discarded first answer never reaches the critic");
    }

    private static string Record(string userMessage) =>
        JsonSerializer.Serialize(new
        {
            userMessage,
            assistantText = "Paris.",
            toolName = "",
            toolArgumentsJson = ""
        });

    private static ISampleValidationPipeline Create(out IHeadlessToolExecutor executor) => Create(out executor, out _);

    private static ISampleValidationPipeline Create(out IHeadlessToolExecutor executor, out IStructuredAgentRunner runner)
    {
        executor = Substitute.For<IHeadlessToolExecutor>();
        _ = executor.ExecuteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                    .Returns(Executed("ok"));
        runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(Answered("""{"assistantText":"Grounded answer."}"""));
        return new SampleValidationPipeline(executor, runner);
    }

    private static HeadlessToolOutcome Executed(string? result) =>
        new()
        {
            Kind = HeadlessToolOutcomeKind.Executed,
            Result = result,
            Reason = "read-local"
        };

    private static StructuredAgentResult Answered(string text) =>
        new()
        {
            Success = true,
            Text = text,
            FailureReason = null
        };

    private static SampleValidationContext Context() =>
        Context(TrainingSampleLabel.Good, new HashSet<string>(StringComparer.Ordinal));

    private static SampleValidationContext Context(TrainingSampleLabel requestedLabel,
        ISet<string> acceptedUserMessages,
        IChatClient? criticChatClient = null,
        string toolSchema = ToolSchema) =>
        new()
        {
            Definition = new DatasetDefinitionBodyV1
            {
                TeacherModelName = "teacher.gguf",
                TeacherOutputMode = TeacherOutputMode.ValidateAfter,
                SystemInstructions = "produce examples",
                Temperature = 0.4f,
                CriticEnabled = criticChatClient is not null,
                CriticModelName = criticChatClient is null ? null : "critic.gguf",
                Tools = [new DatasetToolSnapshotV1("read_file", "Reads a file.", toolSchema, RequiresApproval: false, ToolCategory.ReadLocal)]
            },
            Kind = "tool-call",
            RequestedLabel = requestedLabel,
            RecordSchema = RecordSchema,
            CriticChatClient = criticChatClient,
            TeacherChatClient = Teacher,
            Seed = "42",
            FenceSeed = FenceSeed,
            AcceptedUserMessages = acceptedUserMessages
        };
}
