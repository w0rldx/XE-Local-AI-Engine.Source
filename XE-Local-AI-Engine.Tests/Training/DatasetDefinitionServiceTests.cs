namespace XE_Local_AI_Engine.Tests.Training;

using System.Text.Json;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class DatasetDefinitionServiceTests
{
    /// <summary>A qwen35-based native decision model whose name looks like any chat GGUF.</summary>
    private const string DecisionModelName = "ggml-org/Kev-4B-GGUF:Q4_K_M";

    private const string Teacher = "rt:llamacpp/teacher.gguf";

    [Test]
    [Arguments(2000)]
    [Arguments(int.MaxValue)]
    public async Task Definition_CountsExceedingTheCombinedLimit_AreRejectedBeforeSave(int firstCount)
    {
        var harness = new Harness();
        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            SampleKinds = [new("tool-call", firstCount, TrainingSampleLabel.Good), new("answer", 1, TrainingSampleLabel.Good)]
        })));

        AssertEx.Contains(exception.Message, "2000 samples");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Definition_MissingSampleTargets_AreRejected(bool missingCollection)
    {
        var harness = new Harness();
        _ = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            SampleKinds = missingCollection ? null! : [null!]
        })));
    }

    [Test]
    public async Task Definition_CountsAtTheCombinedLimit_AreAccepted()
    {
        var harness = new Harness();
        _ = await harness.Service.CreateAsync(Draft(Body() with
        {
            SampleKinds = [new("tool-call", 1999, TrainingSampleLabel.Good), new("answer", 1, TrainingSampleLabel.Good)]
        }));

        AssertEx.Equal(2000, harness.Saved().SampleKinds.Sum(static kind => kind.Count));
    }

    [Test]
    [Arguments(0.04)]
    [Arguments(0.31)]
    [Arguments(0.0)]
    [Arguments(1.0)]
    public async Task Definition_HoldoutFraction_BoundsValidated(double fraction)
    {
        var harness = new Harness();

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            HoldoutFraction = fraction
        })));

        AssertEx.Contains(exception.Message, "hold-out fraction");
    }

    [Test]
    [Arguments(0.05)]
    [Arguments(0.10)]
    [Arguments(0.30)]
    public async Task Definition_HoldoutFraction_WithinBounds_IsAccepted(double fraction)
    {
        var harness = new Harness();

        _ = await harness.Service.CreateAsync(Draft(Body() with
        {
            HoldoutFraction = fraction
        }));

        AssertEx.Equal(fraction, harness.Saved().HoldoutFraction);
    }

    /// <summary>A reranker or embedder teacher is refused at save rather than left to fail at generation.</summary>
    [Test]
    [Arguments("rt:llamacpp/gpustack/bge-reranker-v2-m3-GGUF:Q4_K_M")]
    [Arguments("rt:llamacpp/nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M")]
    [Arguments("rt:llamacpp/" + DecisionModelName)]
    public async Task Definition_NonTextGenerationTeacher_IsRefusedAtSave(string teacher)
    {
        var harness = new Harness();

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            TeacherModelName = teacher
        })));

        AssertEx.Contains(exception.Message, "not a text-generation model");
    }

    /// <summary>A bare key classifies as its GGUF, so without the stale check the definition would save an id that can never run.</summary>
    [Test]
    public async Task Definition_BareTeacherKey_IsRefusedWithTheSharedText()
    {
        var harness = new Harness();

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            TeacherModelName = "teacher.gguf"
        })));

        AssertEx.Equal("'teacher.gguf' is not a model id this node can route. Re-select the teacher model. Installed as rt:llamacpp/teacher.gguf.",
            exception.Message);
    }

    [Test]
    public async Task Definition_BareCriticKey_IsRefusedWithTheSharedText()
    {
        var harness = new Harness();

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            CriticEnabled = true,
            CriticModelName = "teacher.gguf"
        })));

        AssertEx.Equal("'teacher.gguf' is not a model id this node can route. Re-select the critic model. Installed as rt:llamacpp/teacher.gguf.",
            exception.Message);
    }

    [Test]
    public async Task Definition_DefaultHoldoutFraction_IsTenPercent()
    {
        var harness = new Harness();

        _ = await harness.Service.CreateAsync(Draft(Body()));

        AssertEx.Equal(expected: 0.10, harness.Saved().HoldoutFraction);
    }

    [Test]
    public async Task Definition_ToolSnapshot_CarriesTheComposedApprovalNotTheCatalogDefault()
    {
        var harness = new Harness();

        _ = await harness.Service.CreateAsync(Draft(Body() with
        {
            Tools = [new DatasetToolSnapshotV1("read_file", null, null, RequiresApproval: false, ToolCategory.Unknown)]
        }));

        var snapshot = harness.Saved().Tools.Single();
        AssertEx.Equal("read_file", snapshot.Name);
        AssertEx.Equal(ToolCategory.ReadLocal, snapshot.Category);
        AssertEx.True(snapshot.RequiresApproval, "The snapshot must carry the policy-composed approval, not the catalog default.");
        _ = harness.Policy.Received(1).RequiresApproval("read_file", ToolCategory.ReadLocal, false);
    }

    [Test]
    [Arguments("""{"type":"object","properties":[]}""", "'properties' is not an object.")]
    // Sent as-is, but tool arguments are always an object, so no call the model makes could satisfy it.
    [Arguments("""{"type":"string"}""", "its root 'type' is not \"object\", and tool arguments are always a JSON object.")]
    public async Task Definition_ToolWhoseSchemaTheEvaluationClientCannotSend_IsRefusedAtSave_BeforeTheStore(string schema, string problem)
    {
        var harness = new Harness(readFileSchema: schema);

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            Tools = [new DatasetToolSnapshotV1("read_file", null, null, RequiresApproval: false, ToolCategory.Unknown)]
        })));

        AssertEx.Equal("The parameter schema of tool 'read_file' cannot be sent to a model: " + problem, exception.Message);
        AssertEx.False(harness.ReachedStore, "a refused definition is never saved");
    }

    [Test]
    public async Task Definition_UnknownTool_IsRejected()
    {
        var harness = new Harness();

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            Tools = [new DatasetToolSnapshotV1("no_such_tool", null, null, RequiresApproval: false, ToolCategory.Unknown)]
        })));

        AssertEx.Contains(exception.Message, "no_such_tool");
    }

    [Test]
    public async Task Definition_NonNumericSeed_IsRejected()
    {
        var harness = new Harness();

        _ = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body() with
        {
            BaseSeed = "not-a-seed"
        })));
    }

    [Test]
    public async Task Definition_ReasoningTeacherInConstrainedMode_IsRejectedWithTheRunnersMessage()
    {
        var harness = new Harness(teacherSupportsThinking: true);

        var exception = await AssertEx.ThrowsAsync<TrainingValidationException>(() => harness.Service.CreateAsync(Draft(Body())));

        AssertEx.Equal("'rt:llamacpp/teacher.gguf' is a reasoning model and cannot be used in Constrained mode; use ValidateAfter.", exception.Message);
    }

    [Test]
    public async Task Definition_ReasoningTeacherInValidateAfterMode_IsAccepted()
    {
        var harness = new Harness(teacherSupportsThinking: true);

        _ = await harness.Service.CreateAsync(Draft(Body() with
        {
            TeacherOutputMode = TeacherOutputMode.ValidateAfter
        }));

        AssertEx.Equal(TeacherOutputMode.ValidateAfter, harness.Saved().TeacherOutputMode);
    }

    private static DatasetDefinitionDraft Draft(DatasetDefinitionBodyV1 body) =>
        new()
        {
            Name = "definition",
            Body = body
        };

    private static DatasetDefinitionBodyV1 Body() =>
        new()
        {
            TeacherModelName = Teacher,
            TeacherOutputMode = TeacherOutputMode.Constrained,
            SystemInstructions = "produce examples",
            SampleKinds = [new DatasetSampleKindTargetV1("tool-call", 4, TrainingSampleLabel.Good)]
        };

    private sealed class Harness
    {
        private TrainingDefinitionInput? _captured;

        public Harness(bool teacherSupportsThinking = false, string? readFileSchema = null)
        {
            var offerProvider = Substitute.For<ILocalToolOfferProvider>();
            _ = offerProvider.GetOfferedToolsAsync(Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<ExternalProviderCloudGrants?>(), Arg.Any<CancellationToken>())
                             .Returns<IReadOnlyList<AllowedToolDto>>([
                                 new AllowedToolDto
                                 {
                                     Id = Guid.NewGuid(),
                                     Name = "read_file",
                                     Location = ToolLocation.ClientLocal,
                                     RequiresApproval = false,
                                     Category = ToolCategory.ReadLocal,
                                     ParameterSchema = readFileSchema
                                 }
                             ]);

            Policy = Substitute.For<IToolApprovalPolicy>();
            _ = Policy.RequiresApproval(Arg.Any<string>(), Arg.Any<ToolCategory>(), Arg.Any<bool>()).Returns(true);

            var store = Substitute.For<ITrainingDatasetStore>();
            _ = store.CreateDefinitionAsync(Arg.Do<TrainingDefinitionInput>(input => _captured = input), Arg.Any<CancellationToken>())
                     .Returns(call => Record(call.Arg<TrainingDefinitionInput>()));

            var capabilities = Substitute.For<IModelCapabilityResolver>();
            _ = capabilities.ResolveAsync(Teacher, Arg.Any<CancellationToken>()).Returns(new ModelCapabilitySnapshot(teacherSupportsThinking, true, false));

            // One installed native decision model: its header decision type, not its name, is what refuses it as a teacher.
            var ggufModels = Substitute.For<IGgufModelStore>();
            _ = ggufModels.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
                          .Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
                              new LocalModelDescriptor
                              {
                                  ModelName = DecisionModelName,
                                  ProviderName = "llamacpp",
                                  IsAvailable = true,
                                  SizeBytes = 1,
                                  ModifiedAt = DateTimeOffset.UnixEpoch,
                                  MaxContextTokens = 8192,
                                  DecisionType = "kev"
                              }
                          ]));

            // The engine lists the teacher GGUF under its routing id, so a stale bare key is refused with that id as the suggestion.
            var engine = Substitute.For<ILocalModelProvider>();
            _ = engine.ProviderName.Returns(EngineRuntimeModelProvider.Name);
            _ = engine.ListModelsAsync(Arg.Any<CancellationToken>())
                      .Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
                          new LocalModelDescriptor
                          {
                              ModelName = Teacher,
                              ProviderName = EngineRuntimeModelProvider.Name,
                              RuntimeId = RuntimeIds.LlamaCpp,
                              ArtifactKey = "teacher.gguf",
                              IsAvailable = true,
                              SizeBytes = 1,
                              ModifiedAt = DateTimeOffset.UnixEpoch,
                              MaxContextTokens = 8192
                          }
                      ]));

            Service = new DatasetDefinitionService(store,
                offerProvider,
                Policy,
                capabilities,
                Substitute.For<IModelClassificationStore>(),
                ggufModels,
                new FakeModelTrustResolver(),
                new LocalModelProviderResolver([engine], EngineRuntimeModelProvider.Name));
        }

        public IDatasetDefinitionService Service { get; }

        public IToolApprovalPolicy Policy { get; }

        public bool ReachedStore => _captured is not null;

        public DatasetDefinitionBodyV1 Saved() =>
            JsonSerializer.Deserialize<DatasetDefinitionBodyV1>(AssertEx.NotNull(_captured, "The service should have reached the store.").DefinitionJson.Span, TrainingJson.Options)!;

        private static TrainingDefinitionRecord Record(TrainingDefinitionInput input) =>
            new()
            {
                Id = Guid.NewGuid(),
                Name = input.Name,
                Kind = input.Kind,
                DefinitionJson = input.DefinitionJson,
                DefinitionVersion = 1,
                Version = 1,
                CreatedAtUtc = 0,
                UpdatedAtUtc = 0
            };
    }
}
