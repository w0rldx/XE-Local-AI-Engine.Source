namespace XE_Local_AI_Engine.Tests.Training;

using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Runs;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Tests.Chat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Pins that a dataset generates against the definition body it PINNED at creation. Editing a definition between a
///     dataset's creation and its generation must not swap the teacher, the tool snapshot and the instructions while the
///     dataset still claims the older <c>DefinitionVersion</c>.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class DatasetGenerationExecutorTests
{
    [Test]
    public async Task Generation_ReadsThePinnedDefinition_NotTheEditedLiveOne()
    {
        var store = Substitute.For<ITrainingDatasetStore>();

        // The live definition row has since been edited to a different teacher, tool set and instructions. Nothing in
        // the generation path may observe it.
        _ = store.GetDefinitionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                 .Returns(DefinitionRecord(Body("rt:llamacpp/live-teacher.gguf", "LIVE INSTRUCTIONS", "live_tool")));
        _ = store.AppendSampleAsync(Arg.Any<TrainingSampleInput>(), Arg.Any<CancellationToken>())
                 .Returns(new TrainingSampleAppendResult
                 {
                     Sample = null,
                     Duplicate = false
                 });

        StructuredAgentRequest? request = null;
        var runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Do<StructuredAgentRequest>(value => request = value), Arg.Any<CancellationToken>())
                  .Returns(new StructuredAgentResult
                  {
                      Success = true,
                      Text = "{}",
                      FailureReason = null
                  });

        SampleValidationContext? validationContext = null;
        var pipeline = Substitute.For<ISampleValidationPipeline>();
        _ = pipeline.ValidateAsync(Arg.Any<string>(), Arg.Do<SampleValidationContext>(value => validationContext = value), Arg.Any<CancellationToken>())
                    .Returns(Accepted());

        var requestedModels = new List<string>();
        var executor = new DatasetGenerationExecutor(store, runner, pipeline, Resolver(requestedModels), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(Body("rt:llamacpp/pinned-teacher.gguf", "PINNED INSTRUCTIONS", "pinned_tool"))), CancellationToken.None);

        var teacherTurn = AssertEx.NotNull(request, "The teacher turn must have been composed.");
        AssertEx.Equal("rt:llamacpp/pinned-teacher.gguf", teacherTurn.ModelName);
        AssertEx.Contains(teacherTurn.SystemInstructions, "PINNED INSTRUCTIONS");
        AssertEx.Contains(teacherTurn.SystemInstructions, "pinned_tool");
        AssertEx.False(teacherTurn.SystemInstructions.Contains("live_tool", StringComparison.Ordinal),
            "The edited definition's tool snapshot must never reach the teacher.");

        AssertEx.Equal("rt:llamacpp/pinned-teacher.gguf", requestedModels.Single());
        AssertEx.Equal("rt:llamacpp/pinned-teacher.gguf",
            AssertEx.NotNull(validationContext, "The pipeline is handed the definition it validates against.").Definition.TeacherModelName);

        _ = await store.DidNotReceiveWithAnyArgs().GetDefinitionAsync(Guid.Empty, default);
        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(), DatasetGenerationWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Generation_HandsThePipelineTheTeacher_TheSampleSeed_AndTheDatasetFenceSeed()
    {
        // The answer turn reuses the sample's seed (seed + 1 is the next sample's) and a fence keyed by the dataset, so a
        // seeded generation reproduces its answers.
        var store = Substitute.For<ITrainingDatasetStore>();
        _ = store.AppendSampleAsync(Arg.Any<TrainingSampleInput>(), Arg.Any<CancellationToken>())
                 .Returns(new TrainingSampleAppendResult
                 {
                     Sample = null,
                     Duplicate = false
                 });
        var requests = new List<StructuredAgentRequest>();
        var runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Do<StructuredAgentRequest>(requests.Add), Arg.Any<CancellationToken>())
                  .Returns(new StructuredAgentResult
                  {
                      Success = true,
                      Text = "{}",
                      FailureReason = null
                  });
        var contexts = new List<SampleValidationContext>();
        var pipeline = Substitute.For<ISampleValidationPipeline>();
        _ = pipeline.ValidateAsync(Arg.Any<string>(), Arg.Do<SampleValidationContext>(contexts.Add), Arg.Any<CancellationToken>())
                    .Returns(Accepted());
        var fenceSeeds = NodeChatStreamServiceTestSupport.CreateFenceSeedProvider();
        var dataset = Dataset(Body("rt:llamacpp/teacher.gguf", "instructions", "tool") with
        {
            BaseSeed = "40",
            SampleKinds = [new DatasetSampleKindTargetV1("rivers", Count: 2, TrainingSampleLabel.Good)]
        });
        var executor = new DatasetGenerationExecutor(store, runner, pipeline, Resolver([]), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), fenceSeeds, NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(dataset), CancellationToken.None);

        AssertEx.Equal("40,41", string.Join(',', requests.Select(static request => request.Seed)));
        AssertEx.Equal("40,41", string.Join(',', contexts.Select(static context => context.Seed)));
        AssertEx.True(contexts.All(context => context.FenceSeed == fenceSeeds.DeriveSeed(dataset.Id)), "every sample is fenced with the dataset's seed");
        AssertEx.NotNull(contexts[0].TeacherChatClient);
    }

    [Test]
    public async Task Generation_WhenTheDatasetPredatesPinning_FailsWithAReason()
    {
        var store = Substitute.For<ITrainingDatasetStore>();
        _ = store.GetDefinitionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                 .Returns(DefinitionRecord(Body("rt:llamacpp/live-teacher.gguf", "LIVE INSTRUCTIONS", "live_tool")));
        var runner = Substitute.For<IStructuredAgentRunner>();

        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver([]), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(pinnedBody: null)), CancellationToken.None);

        // Falling back to the live definition would be exactly the silent re-shaping the pin exists to prevent, so the
        // dataset fails with an operator-facing reason instead.
        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            DatasetDefinitionService.UnpinnedDatasetReason,
            Arg.Any<CancellationToken>());
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
    }

    [Test]
    public async Task Generation_WhenThePinnedToolSchemaCannotBeSent_FailsWithTheNamedRefusal_BeforeAnyTeacherTurn()
    {
        // Pinned before the wire check existed: the unreadable property name would otherwise throw inside argument
        // validation and fail the run with the generic reason.
        const string Schema = """{"type":"object","properties":{"\uD800":{"type":"string"}}}""";
        var store = Substitute.For<ITrainingDatasetStore>();
        var runner = Substitute.For<IStructuredAgentRunner>();
        var requestedModels = new List<string>();
        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver(requestedModels), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);
        var body = Body("rt:llamacpp/teacher.gguf", "instructions", "lookup") with
        {
            Tools = [new DatasetToolSnapshotV1("lookup", "looks a thing up", Schema, RequiresApproval: false, ToolCategory.ReadLocal)]
        };

        await executor.ExecuteAsync(Work(Dataset(body)), CancellationToken.None);

        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            AssertEx.NotNull(ToolSchemaWireCheck.RefusalOrNull("lookup", Schema)),
            Arg.Any<CancellationToken>());
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        AssertEx.Empty(requestedModels, "no teacher client is built for a run that cannot validate its samples");
    }

    [Test]
    public async Task Generation_OverLimitPinnedTargets_FailBeforeBuildingTheTeacher()
    {
        var store = Substitute.For<ITrainingDatasetStore>();
        var requestedModels = new List<string>();
        var executor = new DatasetGenerationExecutor(store, Substitute.For<IStructuredAgentRunner>(), Substitute.For<ISampleValidationPipeline>(),
            Resolver(requestedModels), Events(), new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(),
            NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);
        var body = Body("rt:llamacpp/teacher.gguf", "instructions", "tool") with
        {
            SampleKinds = [new("tool-call", 2000, TrainingSampleLabel.Good), new("answer", 1, TrainingSampleLabel.Good)]
        };

        await executor.ExecuteAsync(Work(Dataset(body)), CancellationToken.None);

        AssertEx.Empty(requestedModels);
        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            Arg.Is<string>(reason => reason.Contains("2000 samples", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Generation_WithAnExternalTeacher_FailsTheRunWithoutBuildingAClient()
    {
        // Guarded at the EXECUTOR as well as in the runner: this is the seam that resolves a provider and constructs
        // the chat client, so reaching it with an ext: id would open a live connection to the external endpoint before
        // the runner's own guard ever saw the first turn.
        var store = Substitute.For<ITrainingDatasetStore>();
        var requestedModels = new List<string>();
        var executor = new DatasetGenerationExecutor(store,
            Substitute.For<IStructuredAgentRunner>(),
            Substitute.For<ISampleValidationPipeline>(),
            Resolver(requestedModels),
            Events(),
            new TrainingRunCancellationRegistry(),
            new FakeModelTrustResolver(),
            NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(Body("ext:local-box/qwen3", "instructions", "tool"))), CancellationToken.None);

        AssertEx.Empty(requestedModels);
        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            Arg.Is<string>(reason => reason.Contains("external model", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Generation_WithAnExternalCritic_FailsTheRun()
    {
        // The critic never passes through the teacher runner, so the executor is the ONLY place its model is checked.
        var store = Substitute.For<ITrainingDatasetStore>();
        var body = Body("rt:llamacpp/teacher.gguf", "instructions", "tool") with
        {
            CriticEnabled = true,
            CriticModelName = "ext:local-box/qwen3"
        };
        var executor = new DatasetGenerationExecutor(store,
            Substitute.For<IStructuredAgentRunner>(),
            Substitute.For<ISampleValidationPipeline>(),
            Resolver([]),
            Events(),
            new TrainingRunCancellationRegistry(),
            new FakeModelTrustResolver(),
            NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(body)), CancellationToken.None);

        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            Arg.Is<string>(reason => reason.Contains("external model", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    /// <summary>A pinned bare key is refused in the shared words before any client exists, not answered as a cloud teacher.</summary>
    [Test]
    public async Task Generation_WithAStaleTeacher_FailsWithTheSharedTextWithoutBuildingAClient()
    {
        var store = Substitute.For<ITrainingDatasetStore>();
        var runner = Substitute.For<IStructuredAgentRunner>();
        var requestedModels = new List<string>();
        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver(requestedModels), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(Body("my-model:Q4_K_M", "instructions", "tool"))), CancellationToken.None);

        AssertEx.Empty(requestedModels);
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            "'my-model:Q4_K_M' is not a model id this node can route. Re-select the teacher model in the dataset definition, then create a new dataset.",
            Arg.Any<CancellationToken>());
    }

    /// <summary>Both pinned ids are checked before the loop: a stale critic costs zero teacher calls.</summary>
    [Test]
    public async Task Generation_WithAStaleCritic_FailsBeforeAnyTeacherCall()
    {
        var store = Substitute.For<ITrainingDatasetStore>();
        var runner = Substitute.For<IStructuredAgentRunner>();
        var requestedModels = new List<string>();
        var body = Body("rt:llamacpp/teacher.gguf", "instructions", "tool") with
        {
            CriticEnabled = true,
            CriticModelName = "critic.gguf"
        };
        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver(requestedModels), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(body)), CancellationToken.None);

        AssertEx.Empty(requestedModels);
        _ = await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            "'critic.gguf' is not a model id this node can route. Re-select the critic model in the dataset definition, then create a new dataset.",
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Generation_ThatRejectsEverySample_FailsWithTheCountsAndReasons_NotReady()
    {
        // A reasoning teacher had every sample rejected and the dataset still read Ready / Succeeded with zero samples.
        var store = Substitute.For<ITrainingDatasetStore>();
        var runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(new StructuredAgentResult
                      {
                          Success = true,
                          Text = "{}",
                          FailureReason = null
                      },
                      new StructuredAgentResult
                      {
                          Success = true,
                          Text = "{}",
                          FailureReason = null
                      },
                      new StructuredAgentResult
                      {
                          Success = false,
                          Text = string.Empty,
                          FailureReason = "The teacher returned an empty completion."
                      });
        var pipeline = Substitute.For<ISampleValidationPipeline>();
        _ = pipeline.ValidateAsync(Arg.Any<string>(), Arg.Any<SampleValidationContext>(), Arg.Any<CancellationToken>())
                    .Returns(new SampleValidationOutcome
                    {
                        Accepted = false,
                        RejectionReason = "Required property 'userMessage' is missing.",
                        Label = TrainingSampleLabel.Good,
                        Content = null,
                        Validation = new TrainingSampleValidationV1
                        {
                            Passed = false
                        }
                    });
        var body = Body("rt:llamacpp/teacher.gguf", "instructions", "tool") with
        {
            SampleKinds = [new DatasetSampleKindTargetV1("rivers", Count: 3, TrainingSampleLabel.Good)]
        };
        var executor = new DatasetGenerationExecutor(store, runner, pipeline, Resolver([]), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(body)), CancellationToken.None);

        _ = await store.Received(1).CompleteGenerationAsync(Arg.Any<Guid>(),
            DatasetGenerationWorkStatus.Failed,
            "No usable samples: all 3 generated samples were rejected. Most frequent reasons: Required property 'userMessage' is missing. (2x); The teacher returned an empty completion. (1x)",
            Arg.Any<CancellationToken>());
        _ = await store.DidNotReceive().CompleteGenerationAsync(Arg.Any<Guid>(), DatasetGenerationWorkStatus.Succeeded, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await store.Received(3).RecordRejectedSampleAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OperatorCancel_AfterTheLastRejection_EndsCancelled_NotFailed()
    {
        // Reviewer-found: the zero-sample branch could emit a "Failed" hub event and then store Cancelled.
        var store = Substitute.For<ITrainingDatasetStore>();
        var registry = new TrainingRunCancellationRegistry();
        var dataset = Dataset(Body("rt:llamacpp/teacher.gguf", "instructions", "tool"));
        var runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(_ =>
                  {
                      AssertEx.True(registry.Cancel(dataset.Id), "the generation must be registered while its turn runs.");
                      return new StructuredAgentResult
                      {
                          Success = false,
                          Text = string.Empty,
                          FailureReason = "x"
                      };
                  });
        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver([]), Events(),
            registry, new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(dataset), CancellationToken.None);

        _ = await store.Received(1).CompleteGenerationAsync(dataset.Id, DatasetGenerationWorkStatus.Cancelled, null, Arg.Any<CancellationToken>());
        _ = await store.DidNotReceive().CompleteGenerationAsync(Arg.Any<Guid>(), DatasetGenerationWorkStatus.Failed, Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task OperatorCancel_DuringTheFailedCommit_PublishesNoFailedEvent()
    {
        // A cancel landing inside the store commit must not leave a live "Failed" event over a stored Cancelled.
        var store = Substitute.For<ITrainingDatasetStore>();
        var registry = new TrainingRunCancellationRegistry();
        var dataset = Dataset(Body("rt:llamacpp/teacher.gguf", "instructions", "tool"));
        _ = store.CompleteGenerationAsync(dataset.Id, DatasetGenerationWorkStatus.Failed, Arg.Any<string?>(), Arg.Any<CancellationToken>())
                 .Returns<TrainingDatasetRecord>(_ =>
                 {
                     AssertEx.True(registry.Cancel(dataset.Id), "the generation must be registered while it commits.");
                     throw new OperationCanceledException();
                 });
        var runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Any<StructuredAgentRequest>(), Arg.Any<CancellationToken>())
                  .Returns(new StructuredAgentResult
                  {
                      Success = false,
                      Text = string.Empty,
                      FailureReason = "x"
                  });
        var events = Events();
        var published = new List<DatasetGenerationEvent>();
        events.EventPublished += (_, args) => published.Add(args.Event);
        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver([]), events,
            registry, new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(dataset), CancellationToken.None);

        _ = await store.Received(1).CompleteGenerationAsync(dataset.Id, DatasetGenerationWorkStatus.Cancelled, null, Arg.Any<CancellationToken>());
        AssertEx.False(published.Any(item => item.Payload.State == nameof(TrainingDatasetStatus.Failed)),
            "the hub must never announce an outcome the store did not keep.");
    }

    [Test]
    public async Task AGenerationFailure_IsPublishedOnlyAfterTheStoreCommittedIt()
    {
        // The operations feed re-reads the list on the Failed event; published first, that read could still see Running.
        var order = new List<string>();
        var store = Substitute.For<ITrainingDatasetStore>();
        var dataset = Dataset(pinnedBody: null);
        _ = store.CompleteGenerationAsync(dataset.Id, DatasetGenerationWorkStatus.Failed, Arg.Any<string?>(), Arg.Any<CancellationToken>())
                 .Returns<TrainingDatasetRecord>(_ =>
                 {
                     order.Add("commit Failed");
                     return dataset;
                 });
        var events = Events();
        events.EventPublished += (_, args) => order.Add($"publish {args.Event.Payload.State}");
        var executor = new DatasetGenerationExecutor(store, Substitute.For<IStructuredAgentRunner>(), Substitute.For<ISampleValidationPipeline>(),
            Resolver([]), events, new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(),
            NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(dataset), CancellationToken.None);

        AssertEx.Equal("commit Failed | publish Failed", string.Join(" | ", order));
    }

    [Test]
    public async Task AGenerationFailure_WhoseCommitThrows_StillPublishesItsFailedEvent()
    {
        var store = Substitute.For<ITrainingDatasetStore>();
        var dataset = Dataset(pinnedBody: null);
        _ = store.CompleteGenerationAsync(dataset.Id, DatasetGenerationWorkStatus.Failed, Arg.Any<string?>(), Arg.Any<CancellationToken>())
                 .Returns<TrainingDatasetRecord>(_ => throw new InvalidOperationException("database is locked"));
        var events = Events();
        var published = new List<DatasetGenerationEvent>();
        events.EventPublished += (_, args) => published.Add(args.Event);
        var executor = new DatasetGenerationExecutor(store, Substitute.For<IStructuredAgentRunner>(), Substitute.For<ISampleValidationPipeline>(),
            Resolver([]), events, new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(),
            NullLogger<DatasetGenerationExecutor>.Instance);

        _ = await AssertEx.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Work(dataset), CancellationToken.None));

        AssertEx.Equal(DatasetDefinitionService.UnpinnedDatasetReason,
            published.Single(item => item.Payload.State == nameof(TrainingDatasetStatus.Failed)).Payload.Reason);
    }

    [Test]
    public async Task TheComposedTeacherPrompt_IsWhatTheEchoCheckRecognises()
    {
        // The echo check is derived from the prompt template; this pins that the two cannot drift apart.
        var store = Substitute.For<ITrainingDatasetStore>();
        StructuredAgentRequest? request = null;
        var runner = Substitute.For<IStructuredAgentRunner>();
        _ = runner.RunAsync(Arg.Any<IChatClient>(), Arg.Do<StructuredAgentRequest>(value => request = value), Arg.Any<CancellationToken>())
                  .Returns(new StructuredAgentResult
                  {
                      Success = false,
                      Text = string.Empty,
                      FailureReason = "x"
                  });
        var executor = new DatasetGenerationExecutor(store, runner, Substitute.For<ISampleValidationPipeline>(), Resolver([]), Events(),
            new TrainingRunCancellationRegistry(), new FakeModelTrustResolver(), NodeChatStreamServiceTestSupport.CreateFenceSeedProvider(), NullLogger<DatasetGenerationExecutor>.Instance);

        await executor.ExecuteAsync(Work(Dataset(Body("rt:llamacpp/teacher.gguf", "instructions", "tool"))), CancellationToken.None);

        var prompt = AssertEx.NotNull(request).UserPrompt;
        AssertEx.True(DatasetGenerationExecutor.EchoesTeacherPrompt(prompt), prompt);
        AssertEx.True(DatasetGenerationExecutor.EchoesTeacherPrompt(prompt[..(prompt.IndexOf(". ", StringComparison.Ordinal) + 1)]),
            "The first sentence alone is the echo shape seen live.");
    }

    private static DatasetDefinitionBodyV1 Body(string teacher, string instructions, string toolName) =>
        new()
        {
            TeacherModelName = teacher,
            TeacherOutputMode = TeacherOutputMode.ValidateAfter,
            SystemInstructions = instructions,
            Tools = [new DatasetToolSnapshotV1(toolName, "does a thing", """{"type":"object"}""", RequiresApproval: false, ToolCategory.ReadLocal)],
            SampleKinds = [new DatasetSampleKindTargetV1("tool-call", Count: 1, TrainingSampleLabel.Good)]
        };

    /// <summary>A null body is a dataset created before pinning existed — the only way the column reads as absent.</summary>
    private static TrainingDatasetRecord Dataset(DatasetDefinitionBodyV1? pinnedBody)
    {
        ReadOnlyMemory<byte>? definitionJson = pinnedBody is null
            ? null
            : new ReadOnlyMemory<byte>(JsonSerializer.SerializeToUtf8Bytes(pinnedBody, TrainingJson.Options));
        return new TrainingDatasetRecord
        {
            Id = Guid.NewGuid(),
            DefinitionId = Guid.NewGuid(),
            DefinitionVersion = 1,
            DefinitionJson = definitionJson,
            Name = "dataset",
            Status = TrainingDatasetStatus.Generating,
            Revision = 1,
            ContentFingerprint = null,
            TotalSampleCount = 0,
            GoodSampleCount = 0,
            BadSampleCount = 0,
            RejectedSampleCount = 0,
            DuplicateSampleCount = 0,
            Version = 1,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0,
            WorkStatus = DatasetGenerationWorkStatus.Running,
            WorkErrorMessage = null
        };
    }

    private static DatasetGenerationClaimedWork Work(TrainingDatasetRecord dataset) =>
        new()
        {
            QueueSequence = 1,
            DatasetId = dataset.Id,
            Version = dataset.Version,
            Dataset = dataset
        };

    private static TrainingDefinitionRecord DefinitionRecord(DatasetDefinitionBodyV1 body) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "definition",
            Kind = TrainingDatasetKind.ToolCalling,
            DefinitionJson = JsonSerializer.SerializeToUtf8Bytes(body, TrainingJson.Options),
            DefinitionVersion = 2,
            Version = 2,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };

    private static SampleValidationOutcome Accepted() =>
        new()
        {
            Accepted = true,
            RejectionReason = null,
            Label = TrainingSampleLabel.Good,
            Content = new TrainingSampleContentV1
            {
                Parts = [new TrainingSamplePartV1("user", 0, "hi")]
            },
            Validation = new TrainingSampleValidationV1
            {
                Passed = true
            }
        };

    private static DatasetGenerationEventBuffer Events() =>
        new(Options.Create(new DatasetGenerationEventBufferOptions()));

    /// <summary>Records every model name the executor asked to resolve; the teacher it reaches is the pin under test.</summary>
    private static ILocalModelProviderResolver Resolver(List<string> requestedModels)
    {
        var provider = Substitute.For<ILocalModelProvider>();
        _ = provider.ProviderName.Returns("llamacpp");
        _ = provider.CreateChatClient(Arg.Any<LocalModelSelection>()).Returns(_ => new StubChatClient());

        var resolver = Substitute.For<ILocalModelProviderResolver>();
        _ = resolver.ResolveProviderForModelAsync(Arg.Do<string>(requestedModels.Add), Arg.Any<CancellationToken>()).Returns(provider);
        return resolver;
    }

    private sealed class StubChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{}")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            return serviceType.IsInstanceOfType(this) && serviceKey is null ? this : null;
        }

        public void Dispose()
        {
        }
    }
}
