namespace XE_Local_AI_Engine.Tests.Training.Evaluation;

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Client.Services.Training.Runs;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Pins that an evaluation scores against the definition body the DATASET pinned, not the live row: tool offers
///     and system instructions are the whole question, so a later edit would score tools the dataset never showed.
/// </summary>
/// <remarks>Trajectories come from the run's immutable corpus; a later review edit cannot alter a queued run.</remarks>
[Category(TestCategories.Unit)]
public sealed class EvaluationRunExecutorTests : IDisposable
{
    private static readonly Guid DatasetId = Guid.NewGuid();
    private static readonly Guid SampleId = Guid.NewGuid();
    private static readonly Guid SecondSampleId = Guid.NewGuid();

    /// <summary>What the run froze and the membership carries; later live-dataset changes are irrelevant to replay.</summary>
    private static readonly string FrozenFingerprint = "v1:" + new string('a', count: 64);

    private readonly FixedNodeSqliteKeyHolder _keyHolder = new(RandomNumberGenerator.GetBytes(32));
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _keyHolder.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task Evaluation_OffersThePinnedToolSnapshot_NotTheEditedLiveOne()
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>())
                    .Returns(Dataset(Body("PINNED INSTRUCTIONS", "pinned_tool")));

        // The live definition has since been edited. Reading it here is the bug under test.
        _ = datasets.GetDefinitionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(DefinitionRecord(Body("LIVE INSTRUCTIONS", "live_tool")));
        var evaluation = Evaluation();
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Any<IReadOnlyList<TrainingEvaluationResultEntry>>(), Arg.Any<CancellationToken>())
                 .Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);

        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Equal("pinned_tool", AssertEx.NotNull(client.LastOptions, "The model must have been asked one question.").Tools!.Single().Name);
        AssertEx.Contains(client.LastSystemMessage ?? string.Empty, "PINNED INSTRUCTIONS");
        _ = await datasets.DidNotReceiveWithAnyArgs().GetDefinitionAsync(Guid.Empty, default);
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Evaluation_WhenTheDatasetPredatesPinning_IsRejectedWithAReason()
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(pinnedBody: null));
        _ = datasets.GetDefinitionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(DefinitionRecord(Body("LIVE INSTRUCTIONS", "live_tool")));

        var evaluation = Evaluation();
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);

        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        _ = await store.Received(1).CompleteAsync(evaluation.Id,
            TrainingWorkStatus.Failed,
            DatasetDefinitionService.UnpinnedDatasetReason,
            Arg.Any<CancellationToken>());
        AssertEx.Null(client.LastOptions, "No model may be consulted when the body being scored against is unknown.");
    }

    /// <summary>
    ///     A sample edited between evaluation creation and claim (or before resume) moves the live dataset, but the
    ///     already-created evaluation must continue to answer the exact frozen questions it was queued against.
    /// </summary>
    [Test]
    public async Task Evaluation_WhenTheLiveDatasetDrifts_ReplaysTheImmutableFrozenCorpus()
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>())
                    .Returns(Dataset(Body("PINNED INSTRUCTIONS", "pinned_tool"), "v1:" + new string('b', count: 64)));
        var evaluation = Evaluation();
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Any<IReadOnlyList<TrainingEvaluationResultEntry>>(), Arg.Any<CancellationToken>())
                 .Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);

        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
        AssertEx.NotNull(client.LastOptions, "Evaluation must replay the run-owned freeze even when live review state moved later.");
        AssertEx.Equal(expected: 2048, client.LastOptions!.MaxOutputTokens!.Value);
        _ = await datasets.DidNotReceiveWithAnyArgs().ListAllSamplesAsync(Guid.Empty, default);
        _ = await store.Received(1).AppendResultsAsync(evaluation.Id, Arg.Any<IReadOnlyList<TrainingEvaluationResultEntry>>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false, "The local model provider could not complete this sample. (HttpRequestException)")]
    [Arguments(true, "The model did not answer within 5 minutes (TaskCanceledException).")]
    public async Task Evaluation_ProviderFailure_IsAnErroredEntryNotAFailedVerdict(bool timeout, string expectedReason)
    {
        const string secret = "https://provider.invalid/?token=secret";
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation();
        TrainingEvaluationResultEntry? verdict = null;
        TrainingRunPayload? progress = null;
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        // The store derives the tally from the appended entry, as TrainingEvaluationStore does.
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Do<IReadOnlyList<TrainingEvaluationResultEntry>>(items => verdict = items.Single()),
                     Arg.Any<CancellationToken>())
                 .Returns(callInfo => evaluation with
                 {
                     ScoredCount = 1,
                     PerKindJson = TrainingEvaluationResults.WriteTally(TrainingEvaluationResults.Tally(callInfo.Arg<IReadOnlyList<TrainingEvaluationResultEntry>>()))
                 });
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);
        var events = Substitute.For<ITrainingRunEventBuffer>();
        _ = events.Append(Arg.Any<Guid>(), TrainingRunEventKind.EvaluationProgress, Arg.Do<TrainingRunPayload>(payload => progress = payload));
        using var client = new ThrowingChatClient(timeout ? new TaskCanceledException(secret) : new HttpRequestException(secret));
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, events: events);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        var entry = AssertEx.NotNull(verdict);
        AssertEx.Equal(expectedReason, entry.Reason!, "The reason names the exception type, never its message.");
        AssertEx.False(entry.Reason!.Contains(secret, StringComparison.Ordinal));
        AssertEx.True(entry.Errored, "A provider failure is not a verdict on the model.");
        AssertEx.False(entry.Passed);
        AssertEx.Equal(EvaluationScorer.Version, entry.ScorerVersion);
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
        AssertEx.Equal(expected: 1, AssertEx.NotNull(progress, "Each appended sample publishes progress.").ErroredCount);
    }

    [Test]
    [Arguments(FrozenFixtureMode.Corrupt, "The immutable training corpus failed its integrity check.")]
    [Arguments(FrozenFixtureMode.FreezeMismatch, "The evaluation membership does not name the training run's frozen corpus.")]
    [Arguments(FrozenFixtureMode.MissingHoldout, "The immutable training corpus does not contain every frozen hold-out sample.")]
    public async Task Evaluation_InvalidFrozenCorpus_FailsBeforeConsultingTheModel(FrozenFixtureMode mode, string expectedReason)
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation();
        string? persistedReason = null;
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed, Arg.Do<string?>(reason => persistedReason = reason),
            Arg.Any<CancellationToken>()).Returns(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, mode);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Equal(expectedReason, persistedReason!);
        AssertEx.Null(client.LastOptions, "Corpus validation must finish before model construction or inference.");
    }

    [Test]
    public async Task Evaluation_LegacyV1Corpus_ReplaysThroughTheSequenceToIdMigration()
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation();
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Any<IReadOnlyList<TrainingEvaluationResultEntry>>(), Arg.Any<CancellationToken>())
                 .Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, FrozenFixtureMode.LegacyV1);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.NotNull(client.LastOptions);
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Evaluation_AFreezeFromBeforeToolSchemas_StillReadsItsV2CorpusAndEvaluates()
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation();
        TrainingEvaluationResultEntry? verdict = null;
        var store = StoreFor(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Do<IReadOnlyList<TrainingEvaluationResultEntry>>(items => verdict = items.Single()),
            Arg.Any<CancellationToken>()).Returns(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, FrozenFixtureMode.FreezeV2);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.NotNull(client.LastOptions, "A v2 freeze is evaluable: only training needs the tools a v3 freeze records.");
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
        AssertEx.Equal(SampleId, AssertEx.NotNull(verdict, "The held-out sample was scored.").SampleId);
        AssertEx.Equal(EvaluationScorer.Version, verdict!.ScorerVersion);
    }

    [Test]
    public async Task Evaluation_ABadSampleHeldOutByAnOldFreeze_IsRefusedBeforeScoring()
    {
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation();
        var store = StoreFor(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, FrozenFixtureMode.BadHoldout);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed, EvaluationRunExecutor.BadHoldoutReason, Arg.Any<CancellationToken>());
        AssertEx.Null(client.LastOptions, "A Bad sample must never be scored as a target answer.");
        _ = await store.DidNotReceiveWithAnyArgs().AppendResultsAsync(Guid.Empty, [], default);
    }

    [Test]
    [Arguments(null, false)]
    [Arguments(1, false)]
    [Arguments(2, false)]
    [Arguments(3, true)]
    public async Task Evaluation_ResumingVerdictsOfAnotherScorerVersion_IsRefused(int? storedVersion, bool resumes)
    {
        // A previous attempt scored the first of two hold-out samples; absent scorerVersion is a verdict from before it
        // was recorded (1).
        var versionField = storedVersion is { } version ? $",\"scorerVersion\":{version}" : string.Empty;
        var results = Encoding.UTF8.GetBytes(
            $$"""{"schemaVersion":1,"entries":[{"sampleId":"{{SampleId}}","kind":"tool-call","passed":true,"scoredBy":"deterministic"{{versionField}}}]}""");
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation([SampleId, SecondSampleId]) with
        {
            ResultsJson = results,
            ScoredCount = 1
        };
        var appended = new List<Guid>();
        var store = StoreFor(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Do<IReadOnlyList<TrainingEvaluationResultEntry>>(items => appended.AddRange(items.Select(static item => item.SampleId))),
            Arg.Any<CancellationToken>()).Returns(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        if (resumes)
        {
            AssertEx.Equal(SecondSampleId, appended.Single(), "A resume scores only the sample the earlier attempt did not reach.");
            _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Succeeded, null, Arg.Any<CancellationToken>());
        }
        else
        {
            _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed, EvaluationRunExecutor.ScorerVersionChangedReason,
                Arg.Any<CancellationToken>());
            AssertEx.Null(client.LastOptions, "No verdict of today's rules may be mixed with an older scorer's.");
            AssertEx.Empty(appended);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Evaluation_HarnessOrClientConstructionFailure_IsSanitizedBeforePersistenceAndEvents(bool failDuringClientConstruction)
    {
        const string secret = "Authorization: Bearer resolver-secret";
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var evaluation = Evaluation();
        string? persistedReason = null;
        TrainingRunPayload? published = null;
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed, Arg.Do<string?>(reason => persistedReason = reason),
            Arg.Any<CancellationToken>()).Returns(evaluation);
        var events = Substitute.For<ITrainingRunEventBuffer>();
        _ = events.Append(Arg.Any<Guid>(), TrainingRunEventKind.EvaluationState, Arg.Do<TrainingRunPayload>(payload => published = payload));
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store,
            datasets,
            client,
            evaluation,
            FrozenFixtureMode.Current,
            events,
            harnessFailure: failDuringClientConstruction ? null : new HttpRequestException(secret),
            clientFactoryFailure: failDuringClientConstruction ? new HttpRequestException(secret) : null);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Equal("The evaluation run failed.", persistedReason!);
        AssertEx.Equal("The evaluation run failed.", AssertEx.NotNull(published).Message!);
        AssertEx.False(persistedReason!.Contains(secret, StringComparison.Ordinal));
        AssertEx.False(published!.Message!.Contains(secret, StringComparison.Ordinal));
    }

    [Test]
    public async Task Evaluation_StagedArtifact_UsesControlledHarnessBeforeRegistryActivation()
    {
        var path = Path.Combine(_root, "tuned.gguf");
        _ = Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(path, "gguf");
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("gguf")));
        var artifactId = Guid.NewGuid();
        var evaluation = Evaluation() with
        {
            ModelName = "tuned.gguf",
            ModelContentFingerprint = sha,
            TargetKind = EvaluationModelTargetKind.StagedTrainingArtifact,
            SourceArtifactId = artifactId
        };
        var artifact = new TrainingArtifactRecord
        {
            Id = artifactId,
            RunId = evaluation.TrainingRunId!.Value,
            Kind = TrainingArtifactKind.MergedGguf,
            Path = path,
            Sha256 = sha,
            SizeBytes = 4,
            SmokeState = TrainingArtifactSmokeState.Passed,
            SmokeReason = null,
            CommittedModelName = null,
            Version = 2,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Any<IReadOnlyList<TrainingEvaluationResultEntry>>(), Arg.Any<CancellationToken>())
                 .Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);
        using var client = new RecordingChatClient();
        var factory = Substitute.For<IInferenceChatClientFactory>();
        _ = factory.CreateChatClient(Arg.Any<Uri>(), Arg.Any<string>()).Returns(client);
        var harness = EvaluationHarness();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, artifact: artifact, evaluationHarness: harness,
            chatClientFactory: factory);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        _ = await harness.Received(1).RunAsync(Arg.Is<TransientLlamaServerEvaluationRequest>(request => request.ModelFilePath == path
                                                                                                        && request.AdapterFilePath == null
                                                                                                        && request.ContextTokens == 4096
                                                                                                        && request.LaunchPolicy
                                                                                                        == LlamaServerBenchmarkLaunchPolicy.DeterministicV1),
            Arg.Any<Func<TransientLlamaServerEvaluationProvenance, CancellationToken, Task>>(),
            Arg.Any<Func<TransientLlamaServerEvaluationSession, CancellationToken, Task<TransientLlamaServerEvaluationSession>>>(),
            Arg.Any<CancellationToken>());
        AssertEx.NotNull(client.LastOptions);
        _ = await store.Received(1).BindExecutionProvenanceAsync(evaluation.Id, Arg.Any<ReadOnlyMemory<byte>>(), CancellationToken.None);
    }

    [Test]
    public async Task Evaluation_BaseAndTunedUseEquivalentControlledHarnessPolicy_WithoutOrdinaryProvider()
    {
        var tunedPath = Path.Combine(_root, "tuned-equivalent.gguf");
        _ = Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(tunedPath, "tuned");
        var tunedSha = Convert.ToHexStringLower(SHA256.HashData("tuned"u8));
        var artifactId = Guid.NewGuid();
        var baseEvaluation = Evaluation();
        var tunedEvaluation = Evaluation() with
        {
            ModelName = "tuned-equivalent.gguf",
            ModelContentFingerprint = tunedSha,
            TargetKind = EvaluationModelTargetKind.StagedTrainingArtifact,
            SourceArtifactId = artifactId
        };
        var artifact = new TrainingArtifactRecord
        {
            Id = artifactId,
            RunId = tunedEvaluation.TrainingRunId!.Value,
            Kind = TrainingArtifactKind.MergedGguf,
            Path = tunedPath,
            Sha256 = tunedSha,
            SizeBytes = 5,
            SmokeState = TrainingArtifactSmokeState.Passed,
            SmokeReason = null,
            CommittedModelName = null,
            Version = 2,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var requests = new List<TransientLlamaServerEvaluationRequest>();
        var harness = EvaluationHarness(requests: requests);
        using var client = new RecordingChatClient();
        var baseStore = StoreFor(baseEvaluation);
        var tunedStore = StoreFor(tunedEvaluation);
        var baseExecutor = await CreateExecutorAsync(baseStore, datasets, client, baseEvaluation, evaluationHarness: harness);
        var tunedExecutor = await CreateExecutorAsync(tunedStore, datasets, client, tunedEvaluation, artifact: artifact, evaluationHarness: harness);

        await baseExecutor.ExecuteAsync(Claim(baseEvaluation.Id), CancellationToken.None);
        await tunedExecutor.ExecuteAsync(Claim(tunedEvaluation.Id), CancellationToken.None);

        AssertEx.Equal(expected: 2, requests.Count);
        AssertEx.True(requests.All(static request => request.ContextTokens == 4096));
        AssertEx.True(requests.All(static request => request.LaunchPolicy == LlamaServerBenchmarkLaunchPolicy.DeterministicV1));
        AssertEx.NotEqual(requests[0].ModelFilePath, requests[1].ModelFilePath);
    }

    [Test]
    public async Task Evaluation_ResumingResultsThatDecodeShortOfTheScoredCount_IsRefusedBeforeHarnessLaunch()
    {
        // ScoredCount says one sample was scored, but the stored blob decodes to no entries.
        var evaluation = Evaluation([SampleId, SecondSampleId]) with
        {
            ResultsJson = Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"entries\":[{\"sampleId\":"),
            ScoredCount = 1
        };
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var store = StoreFor(evaluation);
        var harness = EvaluationHarness();
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, evaluationHarness: harness);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Empty(harness.ReceivedCalls());
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed, EvaluationRunExecutor.UnreadableResultsReason,
            Arg.Any<CancellationToken>());
        _ = await store.DidNotReceiveWithAnyArgs().AppendResultsAsync(Guid.Empty, [], default);
    }

    [Test]
    public async Task Evaluation_APinnedSchemaTheEvaluationClientCannotSend_IsRefusedBeforeHarnessLaunch()
    {
        var evaluation = Evaluation();
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool") with
        {
            Tools = [new DatasetToolSnapshotV1("pinned_tool", "does a thing", """{"type":"object","required":"city"}""", RequiresApproval: false, ToolCategory.ReadLocal)]
        }));
        var store = StoreFor(evaluation);
        var harness = EvaluationHarness();
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, evaluationHarness: harness);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Empty(harness.ReceivedCalls());
        AssertEx.Null(client.LastOptions, "No request is made with a schema the client would throw on.");
        _ = await store.Received(1).CompleteAsync(evaluation.Id,
            TrainingWorkStatus.Failed,
            "The parameter schema of tool 'pinned_tool' cannot be sent to a model: 'required' is not an array of strings.",
            Arg.Any<CancellationToken>());
        _ = await store.DidNotReceiveWithAnyArgs().TransitionAsync(Guid.Empty, default, default, default);
    }

    /// <summary>
    ///     The verdict is reached over the argument text the model sent through the real OpenAI adapter: the adapter's
    ///     parsed bag keeps the last of repeated keys and reads unparseable text as no arguments, either of which passed.
    /// </summary>
    [Test]
    [Arguments("""{"path":"good"}""", """{"path":"good"}""", true, null)]
    [Arguments("""{"path":"good"}""", """{"path":"bad","path":"good"}""", false, "could not be validated: Duplicate property 'path'")]
    [Arguments("{}", """{"path":"good""", false, "The model's tool arguments could not be validated:")]
    // A lone surrogate escape in a key throws where the repeated-key check unescapes it: one sample's verdict, not the run.
    [Arguments("{}", """{"\uD800":"x"}""", false, "The model's tool arguments could not be validated: a string or name in it is not valid text")]
    public async Task Evaluation_ScoresTheArgumentTextTheModelSent(string expected, string sent, bool passes, string? reasonStart)
    {
        var evaluation = Evaluation();
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool") with
        {
            Tools =
            [
                new DatasetToolSnapshotV1("pinned_tool", "does a thing", """{"type":"object","properties":{"path":{"type":"string"}}}""",
                    RequiresApproval: false, ToolCategory.ReadLocal)
            ]
        }));
        var store = StoreFor(evaluation);
        var entries = new List<TrainingEvaluationResultEntry>();
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Do<IReadOnlyList<TrainingEvaluationResultEntry>>(entries.AddRange), Arg.Any<CancellationToken>())
                 .Returns(evaluation);
        using var handler = new ToolCallCompletion("pinned_tool", sent);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var client = new OpenAIClient(new ApiKeyCredential("ignored"), new OpenAIClientOptions
                           {
                               Endpoint = new Uri("http://127.0.0.1:1/v1"),
                               Transport = new HttpClientPipelineTransport(http),
                               RetryPolicy = new ClientRetryPolicy(maxRetries: 0)
                           }).GetChatClient("test-model")
                             .AsIChatClient();
        var factory = Substitute.For<IInferenceChatClientFactory>();
        _ = factory.CreateChatClient(Arg.Any<Uri>(), Arg.Any<string>()).Returns(client);
        var executor = await CreateExecutorAsync(store, datasets, client, evaluation, chatClientFactory: factory, sampleArguments: expected);

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Equal(1, entries.Count, "one sample, one verdict");
        var entry = entries[0];
        AssertEx.Equal(passes, entry.Passed, entry.Reason);
        AssertEx.False(entry.Errored, "a malformed call is the model's mistake, not a provider error");
        if (reasonStart is null)
        {
            AssertEx.Null(entry.Reason);
        }
        else
        {
            AssertEx.Contains(AssertEx.NotNull(entry.Reason), reasonStart);
        }
    }

    [Test]
    public async Task Evaluation_InstalledBaseFingerprintReplacement_FailsBeforeHarnessLaunch()
    {
        var evaluation = Evaluation();
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var store = StoreFor(evaluation);
        var harness = EvaluationHarness();
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store,
            datasets,
            client,
            evaluation,
            evaluationHarness: harness,
            installedFingerprint: "v1:replacement");

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Empty(harness.ReceivedCalls());
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed,
            "The exact installed model identity recorded for this evaluation is no longer available.", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Evaluation_AdapterBaseFingerprintReplacement_FailsBeforeHarnessLaunch()
    {
        var path = Path.Combine(_root, "adapter-F16.gguf");
        _ = Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(path, "adapter");
        var sha = Convert.ToHexStringLower(SHA256.HashData("adapter"u8));
        var artifactId = Guid.NewGuid();
        var evaluation = Evaluation() with
        {
            ModelName = "adapter-F16.gguf",
            ModelContentFingerprint = sha,
            TargetKind = EvaluationModelTargetKind.StagedTrainingArtifact,
            SourceArtifactId = artifactId
        };
        var artifact = new TrainingArtifactRecord
        {
            Id = artifactId,
            RunId = evaluation.TrainingRunId!.Value,
            Kind = TrainingArtifactKind.AdapterGguf,
            Path = path,
            Sha256 = sha,
            SizeBytes = 7,
            SmokeState = TrainingArtifactSmokeState.Passed,
            SmokeReason = null,
            CommittedModelName = null,
            Version = 2,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var store = StoreFor(evaluation);
        var harness = EvaluationHarness();
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store,
            datasets,
            client,
            evaluation,
            artifact: artifact,
            evaluationHarness: harness,
            installedFingerprint: "v1:replacement");

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        AssertEx.Empty(harness.ReceivedCalls());
        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed,
            "The exact installed model identity recorded for this evaluation is no longer available.", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Evaluation_InstalledBaseBytesDoNotMatchCoordinatedSnapshot_FailsClosed()
    {
        var evaluation = Evaluation();
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var store = StoreFor(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store,
            datasets,
            client,
            evaluation,
            installedModelSha256: new string('f', 64));

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        _ = await store.Received(1).CompleteAsync(evaluation.Id,
            TrainingWorkStatus.Failed,
            "The transient evaluation base model does not match the coordinated installed identity.",
            Arg.Any<CancellationToken>());
        _ = await store.DidNotReceiveWithAnyArgs()
                       .BindExecutionProvenanceAsync(Guid.Empty, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
    }

    [Test]
    [Arguments(true, true, "The transient evaluation runtime returned incomplete or mismatched launch provenance.")]
    [Arguments(false, false, "The transient evaluation runtime did not provide complete teardown evidence.")]
    public async Task Evaluation_InvalidHarnessEvidence_FailsClosed(bool mismatchedProvenance,
        bool completeTeardown,
        string expectedReason)
    {
        var evaluation = Evaluation();
        var datasets = Substitute.For<ITrainingDatasetStore>();
        _ = datasets.GetDatasetAsync(DatasetId, Arg.Any<CancellationToken>()).Returns(Dataset(Body("PINNED", "pinned_tool")));
        var store = StoreFor(evaluation);
        using var client = new RecordingChatClient();
        var executor = await CreateExecutorAsync(store,
            datasets,
            client,
            evaluation,
            evaluationHarness: EvaluationHarness(mismatchedProvenance: mismatchedProvenance, completeTeardown: completeTeardown));

        await executor.ExecuteAsync(Claim(evaluation.Id), CancellationToken.None);

        _ = await store.Received(1).CompleteAsync(evaluation.Id, TrainingWorkStatus.Failed, expectedReason, Arg.Any<CancellationToken>());
        _ = await store.Received(1)
                       .BindExecutionProvenanceAsync(evaluation.Id, Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
    }

    private async Task<EvaluationRunExecutor> CreateExecutorAsync(ITrainingEvaluationStore store,
        ITrainingDatasetStore datasets,
        IChatClient client,
        TrainingEvaluationRecord evaluation,
        FrozenFixtureMode mode = FrozenFixtureMode.Current,
        ITrainingRunEventBuffer? events = null,
        TrainingArtifactRecord? artifact = null,
        ITransientLlamaServerEvaluationHarness? evaluationHarness = null,
        IInferenceChatClientFactory? chatClientFactory = null,
        Exception? harnessFailure = null,
        Exception? clientFactoryFailure = null,
        string? installedFingerprint = null,
        string? installedModelSha256 = null,
        string sampleArguments = "{}")
    {
        var workspace = new TrainingRunWorkspace(new FakeNodeDataDirectory(_root), _keyHolder);
        var membership = JsonSerializer.Deserialize<TrainingEvaluationMembershipV1>(evaluation.MembershipJson.Span, TrainingJson.Options)!;
        var freeze = new TrainingRunFreezeV1
        {
            FreezeId = membership.FreezeId,
            DatasetContentFingerprint = membership.DatasetContentFingerprint,
            HoldoutSampleIds = membership.HoldoutSampleIds,
            HoldoutSequences = [.. membership.HoldoutSampleIds.Select(static (_, index) => index)]
        };
        var corpus = mode switch
        {
            FrozenFixtureMode.LegacyV1 => Encoding.UTF8.GetBytes(
                """{"sequence":0,"kind":"tool-call","label":"Good","reviewState":"Approved","parts":[{"kind":"user","sequence":0,"content":"call the tool"},{"kind":"tool","sequence":1,"toolName":"pinned_tool","arguments":"{}"}]}""" +
                "\n"),
            FrozenFixtureMode.FreezeV2 => LegacyV2CorpusLine("Good"),
            FrozenFixtureMode.BadHoldout => LegacyV2CorpusLine("Bad"),
            FrozenFixtureMode.MissingHoldout => FrozenTrainingCorpus.Write([Sample(Guid.NewGuid())]),
            _ => FrozenTrainingCorpus.Write(membership.HoldoutSampleIds.Select((id, index) => Sample(id, sequence: index, sampleArguments)))
        };
        if (mode is FrozenFixtureMode.LegacyV1)
        {
            freeze = freeze with
            {
                SchemaVersion = 1
            };
        }

        freeze = freeze with
        {
            FrozenCopySha256 = Convert.ToHexStringLower(SHA256.HashData(corpus.Span))
        };
        if (mode == FrozenFixtureMode.Corrupt)
        {
            corpus = corpus.ToArray().Concat([(byte)' ']).ToArray();
        }

        if (mode == FrozenFixtureMode.FreezeMismatch)
        {
            freeze = freeze with
            {
                FreezeId = Guid.NewGuid()
            };
        }

        await workspace.WriteFrozenDatasetAsync(DatasetId, freeze.FreezeId, corpus, CancellationToken.None);
        var freezeJson = mode is FrozenFixtureMode.FreezeV2 or FrozenFixtureMode.BadHoldout
            ? LegacyV2Freeze(freeze.FreezeId, freeze.FrozenCopySha256)
            : JsonSerializer.SerializeToUtf8Bytes(freeze, TrainingJson.Options);
        var runs = Substitute.For<ITrainingRunStore>();
        _ = runs.GetAsync(membership.TrainingRunId, Arg.Any<CancellationToken>()).Returns(Run(membership.TrainingRunId, freezeJson));
        if (artifact is not null)
        {
            _ = runs.GetArtifactAsync(artifact.Id, Arg.Any<CancellationToken>()).Returns(artifact);
        }

        _ = store.BindExecutionProvenanceAsync(evaluation.Id, Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(evaluation);
        var modelPath = Path.Combine(_root, "base.gguf");
        await File.WriteAllTextAsync(modelPath, "base");
        var installedModels = Substitute.For<ITrainingEvaluationInstalledModelLeaseProvider>();
        var modelBytes = await File.ReadAllBytesAsync(modelPath);
        await using var installedLease = new FixedInstalledModelLease(modelPath,
            installedFingerprint ?? (artifact?.Kind == TrainingArtifactKind.AdapterGguf
                ? "v1:base"
                : evaluation.ModelContentFingerprint ?? string.Empty),
            installedModelSha256
            ?? Convert.ToHexStringLower(SHA256.HashData(modelBytes)),
            modelBytes.LongLength);
        _ = installedModels.AcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                           .Returns(installedLease);
        var factory = chatClientFactory ?? Substitute.For<IInferenceChatClientFactory>();
        if (clientFactoryFailure is not null)
        {
            _ = factory.CreateChatClient(Arg.Any<Uri>(), Arg.Any<string>()).Returns<IChatClient>(_ => throw clientFactoryFailure);
        }
        else if (chatClientFactory is null)
        {
            _ = factory.CreateChatClient(Arg.Any<Uri>(), Arg.Any<string>()).Returns(client);
        }

        return new EvaluationRunExecutor(store, runs, datasets, workspace,
            evaluationHarness ?? EvaluationHarness(harnessFailure),
            factory,
            installedModels,
            events ?? Substitute.For<ITrainingRunEventBuffer>(),
            new TrainingRunCancellationRegistry(), NullLogger<EvaluationRunExecutor>.Instance);
    }

    private static ITrainingEvaluationStore StoreFor(TrainingEvaluationRecord evaluation)
    {
        var store = Substitute.For<ITrainingEvaluationStore>();
        _ = store.GetAsync(evaluation.Id, Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.AppendResultsAsync(evaluation.Id, Arg.Any<IReadOnlyList<TrainingEvaluationResultEntry>>(), Arg.Any<CancellationToken>())
                 .Returns(evaluation);
        _ = store.BindExecutionProvenanceAsync(evaluation.Id, Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(evaluation);
        _ = store.CompleteAsync(evaluation.Id, Arg.Any<TrainingWorkStatus>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(evaluation);
        return store;
    }

    /// <summary>A schema-2 freeze record exactly as it was written before tool schemas were recorded: no <c>tools</c> key.</summary>
    private static byte[] LegacyV2Freeze(Guid freezeId, string frozenCopySha256) =>
        Encoding.UTF8.GetBytes(
            $$"""{"schemaVersion":2,"freezeId":"{{freezeId}}","datasetContentFingerprint":"{{FrozenFingerprint}}","datasetRevision":1,"frozenCopySha256":"{{frozenCopySha256}}","holdoutFraction":0.2,"trainSampleIds":[],"holdoutSampleIds":["{{SampleId}}"],"holdoutSequences":[0]}""");

    /// <summary>One corpus line in the schema-2 line shape a v2 freeze wrote, holding <see cref="SampleId" /> out.</summary>
    private static byte[] LegacyV2CorpusLine(string label) =>
        Encoding.UTF8.GetBytes(
            $$"""{"schemaVersion":2,"sampleId":"{{SampleId}}","sequence":0,"kind":"tool-call","label":"{{label}}","reviewState":"Approved","systemInstructions":"","parts":[{"kind":"user","sequence":0,"content":"call the tool"},{"kind":"tool","sequence":1,"toolName":"pinned_tool","arguments":"{}"}]}""" +
            "\n");

    private static TrainingRunRecord Run(Guid runId, ReadOnlyMemory<byte> freezeJson) =>
        new()
        {
            Id = runId,
            DatasetId = DatasetId,
            DatasetContentFingerprint = FrozenFingerprint,
            DatasetRevision = 1,
            FreezeJson = freezeJson,
            BaseArtifactId = Guid.NewGuid(),
            LinkedInstalledModelName = "tuned-model",
            LinkedModelContentFingerprint = "v1:base",
            OptionsJson = ReadOnlyMemory<byte>.Empty,
            LicenseConfirmationJson = null,
            Status = TrainingRunStatus.Succeeded,
            ProgressJson = null,
            LogTail = null,
            LaunchReceiptJson = null,
            ErrorMessage = null,
            Version = 1,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0,
            WorkStatus = TrainingWorkStatus.Succeeded,
            WorkErrorMessage = null
        };

    private static DatasetDefinitionBodyV1 Body(string instructions, string toolName) =>
        new()
        {
            TeacherModelName = "teacher.gguf",
            SystemInstructions = instructions,
            Tools = [new DatasetToolSnapshotV1(toolName, "does a thing", """{"type":"object"}""", RequiresApproval: false, ToolCategory.ReadLocal)],
            SampleKinds = [new DatasetSampleKindTargetV1("tool-call", Count: 1, TrainingSampleLabel.Good)]
        };

    /// <summary>A null body is a dataset created before pinning existed — the only way the column reads as absent.</summary>
    private static TrainingDatasetRecord Dataset(DatasetDefinitionBodyV1? pinnedBody, string? contentFingerprint = null)
    {
        ReadOnlyMemory<byte>? definitionJson = pinnedBody is null
            ? null
            : new ReadOnlyMemory<byte>(JsonSerializer.SerializeToUtf8Bytes(pinnedBody, TrainingJson.Options));
        return new TrainingDatasetRecord
        {
            Id = DatasetId,
            DefinitionId = Guid.NewGuid(),
            DefinitionVersion = 1,
            DefinitionJson = definitionJson,
            Name = "dataset",
            Status = TrainingDatasetStatus.Ready,
            Revision = 1,
            ContentFingerprint = contentFingerprint ?? FrozenFingerprint,
            TotalSampleCount = 1,
            GoodSampleCount = 1,
            BadSampleCount = 0,
            RejectedSampleCount = 0,
            DuplicateSampleCount = 0,
            Version = 1,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0,
            WorkStatus = DatasetGenerationWorkStatus.Succeeded,
            WorkErrorMessage = null
        };
    }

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

    private static TrainingSampleRecord Sample(Guid? sampleId = null, int sequence = 0, string arguments = "{}")
    {
        var content = new TrainingSampleContentV1
        {
            Parts =
            [
                new TrainingSamplePartV1("user", 0, "call the tool"),
                new TrainingSamplePartV1("tool", 1, ToolName: "pinned_tool", Arguments: arguments)
            ]
        };
        return new TrainingSampleRecord
        {
            Id = sampleId ?? SampleId,
            DatasetId = DatasetId,
            Sequence = sequence,
            Kind = "tool-call",
            Label = TrainingSampleLabel.Good,
            ReviewState = TrainingSampleReviewState.Approved,
            ContentJson = JsonSerializer.SerializeToUtf8Bytes(content, TrainingJson.Options),
            ValidationJson = null,
            Provenance = TrainingSampleProvenance.Generated,
            SourceHash = new string('a', count: 64),
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };
    }

    private static TrainingEvaluationRecord Evaluation(IReadOnlyList<Guid>? holdoutSampleIds = null)
    {
        var membership = new TrainingEvaluationMembershipV1
        {
            TrainingRunId = Guid.NewGuid(),
            FreezeId = Guid.NewGuid(),
            DatasetId = DatasetId,
            DatasetContentFingerprint = FrozenFingerprint,
            HoldoutSampleIds = holdoutSampleIds ?? [SampleId]
        };
        return new TrainingEvaluationRecord
        {
            Id = Guid.NewGuid(),
            TrainingRunId = membership.TrainingRunId,
            ComparisonId = null,
            ModelName = "tuned-model",
            ModelContentFingerprint = "v1:base",
            DatasetId = DatasetId,
            DatasetContentFingerprint = membership.DatasetContentFingerprint,
            MembershipJson = JsonSerializer.SerializeToUtf8Bytes(membership, TrainingJson.Options),
            // Already Running, so the executor scores without a transition the fake store would have to model.
            Status = TrainingEvaluationStatus.Running,
            ResultsJson = null,
            TotalCount = membership.HoldoutSampleIds.Count,
            ScoredCount = 0,
            PassedCount = 0,
            PerKindJson = null,
            ErrorMessage = null,
            Version = 1,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0,
            WorkStatus = TrainingWorkStatus.Running
        };
    }

    private static TrainingWorkClaim Claim(Guid evaluationId) =>
        new()
        {
            QueueSequence = 1,
            Kind = TrainingWorkKind.EvaluationRun,
            TargetId = evaluationId,
            Version = 1,
            Run = null
        };

    private static ITransientLlamaServerEvaluationHarness EvaluationHarness(Exception? failure = null,
        ICollection<TransientLlamaServerEvaluationRequest>? requests = null,
        bool mismatchedProvenance = false,
        bool completeTeardown = true)
    {
        var harness = Substitute.For<ITransientLlamaServerEvaluationHarness>();
        _ = harness.RunAsync(Arg.Any<TransientLlamaServerEvaluationRequest>(),
                       Arg.Any<Func<TransientLlamaServerEvaluationProvenance, CancellationToken, Task>>(),
                       Arg.Any<Func<TransientLlamaServerEvaluationSession, CancellationToken, Task<TransientLlamaServerEvaluationSession>>>(),
                       Arg.Any<CancellationToken>())
                   .Returns(async call =>
                   {
                       if (failure is not null)
                       {
                           throw failure;
                       }

                       var request = call.ArgAt<TransientLlamaServerEvaluationRequest>(0);
                       requests?.Add(request);
                       var model = await FileIdentityAsync(request.ModelFilePath, request.AdapterFilePath);
                       var launch = LaunchReceipt();
                       var binder = call.ArgAt<Func<TransientLlamaServerEvaluationProvenance, CancellationToken, Task>>(1);
                       await binder(new TransientLlamaServerEvaluationProvenance
                       {
                           Model = model,
                           Launch = launch
                       }, CancellationToken.None);
                       var session = new TransientLlamaServerEvaluationSession
                       {
                           BaseAddress = new Uri("http://127.0.0.1:18080/v1"),
                           ModelId = model.ModelId,
                           Model = model,
                           Launch = launch
                       };
                       var body = call.ArgAt<Func<TransientLlamaServerEvaluationSession, CancellationToken,
                           Task<TransientLlamaServerEvaluationSession>>>(2);
                       var value = await body(session, CancellationToken.None);
                       var returnedLaunch = mismatchedProvenance
                           ? launch with
                           {
                               ExecutableVersion = "different"
                           }
                           : launch;
                       return new TransientLlamaServerEvaluationResult<TransientLlamaServerEvaluationSession>
                       {
                           Value = value,
                           Model = model,
                           Launch = returnedLaunch,
                           Teardown = new TransientLlamaServerTeardownEvidence
                           {
                               ProcessId = 42,
                               TreeKillRequested = true,
                               ProcessExitObserved = completeTeardown,
                               ExitObservationTimedOut = !completeTeardown,
                               HandleDisposed = true
                           }
                       };
                   });
        return harness;
    }

    private static async Task<TransientLlamaServerModelProvenance> FileIdentityAsync(string modelPath, string? adapterPath)
    {
        var modelBytes = await File.ReadAllBytesAsync(modelPath);
        var adapterBytes = adapterPath is null ? null : await File.ReadAllBytesAsync(adapterPath);
        return new TransientLlamaServerModelProvenance
        {
            ModelId = Path.GetFileName(modelPath),
            ModelSizeBytes = modelBytes.LongLength,
            ModelSha256 = Convert.ToHexStringLower(SHA256.HashData(modelBytes)),
            AdapterId = adapterPath is null ? null : Path.GetFileName(adapterPath),
            AdapterSizeBytes = adapterBytes?.LongLength,
            AdapterSha256 = adapterBytes is null ? null : Convert.ToHexStringLower(SHA256.HashData(adapterBytes))
        };
    }

    private static LlamaServerLaunchReceipt LaunchReceipt()
    {
        var projection = new LlamaServerLaunchProjection
        {
            AutoFit = false,
            Metrics = true,
            ContextTokens = 4096,
            GpuLayers = null,
            TensorSplit = null,
            OverrideTensor = null,
            CpuMoe = false,
            KvCacheTypeK = null,
            KvCacheTypeV = null,
            FlashAttentionMode = LlamaServerLaunchProjection.FlashAttentionAuto,
            Threads = 4,
            ThreadsBatch = 4,
            BatchSize = 512,
            UbatchSize = 512,
            Parallel = 1,
            SlotContextTokens = null,
            CacheReuse = null,
            CacheRamMiB = 0,
            Jinja = true,
            Pooling = null
        };
        var executableSha256 = new string('e', 64);
        return new LlamaServerLaunchReceipt
        {
            ReceiptVersion = LlamaServerLaunchReceipt.CurrentVersion,
            Variant = GpuVariant.Cuda,
            Os = "linux",
            ExecutableVersion = "v1",
            ExecutableSha256 = executableSha256,
            ManifestSha256 = executableSha256,
            LaunchProjection = projection,
            AuxAssets = new LlamaServerLaunchAuxAssets(HasLora: false, HasMmproj: false, HasDraft: false),
            Placement = new LlamaServerLaunchPlacement(LlamaServerPlacementOutcome.Unknown, null, null),
            EffectiveContextTokens = 4096,
            BenchmarkLaunchPolicy = LlamaServerBenchmarkLaunchPolicy.DeterministicV1
        };
    }

    public enum FrozenFixtureMode
    {
        Current,
        Corrupt,
        FreezeMismatch,
        MissingHoldout,
        LegacyV1,

        /// <summary>A freeze written before tool schemas were recorded (schema 2); its corpus lines are unchanged.</summary>
        FreezeV2,

        /// <summary>A freeze from before Bad samples were kept out of the split, holding a Bad sample out.</summary>
        BadHoldout
    }

    /// <summary>Records the offers and the system turn the executor composed; it never calls anything back.</summary>
    private sealed class RecordingChatClient : IChatClient
    {
        public ChatOptions? LastOptions { get; private set; }

        public string? LastSystemMessage { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            LastSystemMessage = messages.FirstOrDefault(message => message.Role == ChatRole.System)?.Text;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "no call")));
        }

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

    /// <summary>A chat completion making one call to <c>toolName</c> whose argument text is exactly <c>arguments</c>.</summary>
    private sealed class ToolCallCompletion : HttpMessageHandler
    {
        private readonly string _toolName;
        private readonly string _arguments;

        public ToolCallCompletion(string toolName, string arguments)
        {
            _toolName = toolName;
            _arguments = arguments;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = """{"id":"c","object":"chat.completion","created":0,"model":"test-model","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"t","type":"function","function":{"name":"""
                       + JsonSerializer.Serialize(_toolName) + ",\"arguments\":" + JsonSerializer.Serialize(_arguments)
                       + """}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        private readonly Exception _exception;

        public ThrowingChatClient(Exception exception)
        {
            _exception = exception;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(_exception);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            null;

        public void Dispose() { }
    }

    private sealed class FixedInstalledModelLease : ITrainingEvaluationInstalledModelLease
    {
        public FixedInstalledModelLease(string modelFilePath,
            string modelContentFingerprint,
            string modelSha256,
            long modelSizeBytes)
        {
            ModelFilePath = modelFilePath;
            ModelContentFingerprint = modelContentFingerprint;
            ModelSha256 = modelSha256;
            ModelSizeBytes = modelSizeBytes;
        }

        public string ModelFilePath { get; }
        public string ModelContentFingerprint { get; }
        public string ModelSha256 { get; }
        public long ModelSizeBytes { get; }

        public ValueTask DisposeAsync() =>
            ValueTask.CompletedTask;
    }
}
