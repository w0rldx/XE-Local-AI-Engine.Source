namespace XE_Local_AI_Engine.Tests.Training.Evaluation;

using System.Text.Json;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Training.Comparison;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Client.Services.Training.Export;
using XE_Local_AI_Engine.Client.Services.Training.Runs;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A comparison report caches a pure computation. These tests pin that the cache is honest: what a report stores
///     is exactly what recomputing from the two bound evaluations' persisted results and frozen memberships produces.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ComparisonReportServiceTests
{
    private static readonly Guid DatasetId = Guid.NewGuid();

    [Test]
    public async Task Comparison_BindsEvaluationRunIds_ReproducibleFromMembership()
    {
        var membership = Membership([SampleId(1), SampleId(2), SampleId(3), SampleId(4)]);
        var baseEvaluation = Evaluation("base-model",
            membership,
            [
                Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: false), Verdict(3, "no-tool", passed: true),
                Verdict(4, "no-tool", passed: false)
            ]);
        var tunedEvaluation = Evaluation("tuned-model",
            membership,
            [
                Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: true), Verdict(3, "no-tool", passed: true),
                Verdict(4, "no-tool", passed: false)
            ]);

        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.GetAsync(baseEvaluation.Id, Arg.Any<CancellationToken>()).Returns(baseEvaluation);
        _ = evaluations.GetAsync(tunedEvaluation.Id, Arg.Any<CancellationToken>()).Returns(tunedEvaluation);
        TrainingComparisonInput? captured = null;
        _ = evaluations.CreateComparisonAsync(Arg.Do<TrainingComparisonInput>(input => captured = input), Arg.Any<CancellationToken>())
                       .Returns(callInfo => Report(callInfo.Arg<TrainingComparisonInput>()));

        var service = new ComparisonReportService(evaluations, Substitute.For<ITrainingRunStore>(), Substitute.For<IBenchmarkRunStore>());
        var report = await service.CreateAsync(new CreateComparisonCommand
        {
            Name = "base vs tuned",
            BaseEvaluationRunId = baseEvaluation.Id,
            TunedEvaluationRunId = tunedEvaluation.Id
        });

        AssertEx.Equal(baseEvaluation.Id, report.BaseEvaluationRunId);
        AssertEx.Equal(tunedEvaluation.Id, report.TunedEvaluationRunId);

        var stored = AssertEx.NotNull(
            JsonSerializer.Deserialize<TrainingComparisonDeltasV1>(AssertEx.NotNull(captured, "The service must hand the store the deltas it computed.").DeltasJson.Span, TrainingJson.Options),
            "The stored deltas must be readable.");

        // 2/4 versus 3/4 over the SAME frozen membership — the whole reason the two sides are comparable.
        AssertEx.Equal(expected: 0.5d, stored.BaseAccuracy);
        AssertEx.Equal(expected: 0.75d, stored.TunedAccuracy);
        AssertEx.Equal(expected: 0.25d, stored.AccuracyDelta);
        AssertEx.True(stored.AccuracyAvailable);

        var toolCall = AssertEx.NotNull(stored.PerKind.FirstOrDefault(kind => kind.Kind == "tool-call"), "The tool-call kind is reported.");
        AssertEx.Equal(expected: 0.5d, toolCall.BaseAccuracy);
        AssertEx.Equal(expected: 1d, toolCall.TunedAccuracy);
        AssertEx.Equal(expected: 0.5d, toolCall.AccuracyDelta);

        var noTool = AssertEx.NotNull(stored.PerKind.FirstOrDefault(kind => kind.Kind == "no-tool"), "The no-tool kind is reported.");
        AssertEx.Equal(expected: 0d, noTool.AccuracyDelta, "A kind that did not move must report a zero delta, not be omitted.");

        // The reproducibility claim itself: recomputing from what is persisted reproduces what was stored.
        var recomputed = ComparisonReportService.ComputeDeltas(baseEvaluation, tunedEvaluation, baseBenchmark: null, tunedBenchmark: null);
        AssertEx.Equal(JsonSerializer.Serialize(recomputed, TrainingJson.Options), JsonSerializer.Serialize(stored, TrainingJson.Options),
            "A report's deltas must be reproducible from the bound evaluations' persisted results.");
    }

    [Test]
    public void ComputeDeltas_WhenOneSideScoredNothing_MarksAccuracyUnavailable()
    {
        var membership = Membership([SampleId(1)]);
        var scored = Evaluation("tuned-model", membership, [Verdict(1, "tool-call", passed: true)]);
        var empty = Evaluation("base-model", membership, []);

        var deltas = ComparisonReportService.ComputeDeltas(empty, scored, baseBenchmark: null, tunedBenchmark: null);

        // Rendering 0% for a base model that was never installed would read as "it got everything wrong".
        AssertEx.False(deltas.AccuracyAvailable);
        AssertEx.NotNull(deltas.UnavailableReason, "An unavailable section says why.");
        AssertEx.Null(deltas.Benchmark, "With no benchmark pairing there is no benchmark section at all.");
    }

    [Test]
    public void ComputeDeltas_MeasuresAccuracyOnlyOverSamplesJudgedOnBothSides()
    {
        // Sample 2 errored on the base side, sample 3 on the tuned side: neither may move either accuracy.
        var membership = Membership([SampleId(1), SampleId(2), SampleId(3), SampleId(4)]);
        var baseEvaluation = Evaluation("base-model",
            membership,
            [
                Verdict(1, "tool-call", passed: false), Errored(2, "tool-call"), Verdict(3, "tool-call", passed: true),
                Verdict(4, "no-tool", passed: false)
            ]);
        var tunedEvaluation = Evaluation("tuned-model",
            membership,
            [
                Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: false), Errored(3, "tool-call"),
                Verdict(4, "no-tool", passed: true)
            ]);

        var deltas = ComparisonReportService.ComputeDeltas(baseEvaluation, tunedEvaluation, baseBenchmark: null, tunedBenchmark: null);

        AssertEx.Equal(expected: 2, deltas.JudgedCount, "Only samples 1 and 4 were judged on both sides.");
        AssertEx.Equal(expected: 0d, deltas.BaseAccuracy);
        AssertEx.Equal(expected: 1d, deltas.TunedAccuracy);
        AssertEx.Equal(expected: 1d, deltas.AccuracyDelta);
        AssertEx.True(deltas.AccuracyAvailable);
        AssertEx.Equal(expected: 4, deltas.BaseScoredCount, "Attempted counts keep the errored samples.");
        AssertEx.Equal(expected: 1, deltas.BaseErroredCount);
        AssertEx.Equal(expected: 1, deltas.BasePassedCount);
        AssertEx.Equal(expected: 4, deltas.TunedScoredCount);
        AssertEx.Equal(expected: 1, deltas.TunedErroredCount);
        AssertEx.Equal(expected: 2, deltas.TunedPassedCount);

        var toolCall = AssertEx.NotNull(deltas.PerKind.FirstOrDefault(kind => kind.Kind == "tool-call"));
        AssertEx.Equal(expected: 1, toolCall.JudgedTotal);
        AssertEx.Equal(expected: 3, toolCall.BaseTotal);
        AssertEx.Equal(expected: 1, toolCall.BaseErrored);
        AssertEx.Equal(expected: 1, toolCall.TunedErrored);
        AssertEx.Equal(expected: 0d, toolCall.BaseAccuracy, "The base pass on sample 3 errored on the tuned side, so it is not counted.");
        AssertEx.Equal(expected: 1d, toolCall.TunedAccuracy);
    }

    [Test]
    public void ComputeDeltas_WhenEverySampleErroredOnOneSide_MarksAccuracyUnavailable()
    {
        var membership = Membership([SampleId(1), SampleId(2)]);
        var baseEvaluation = Evaluation("base-model", membership, [Errored(1, "tool-call"), Errored(2, "no-tool")]);
        var tunedEvaluation = Evaluation("tuned-model", membership, [Verdict(1, "tool-call", passed: true), Verdict(2, "no-tool", passed: true)]);

        var deltas = ComparisonReportService.ComputeDeltas(baseEvaluation, tunedEvaluation, baseBenchmark: null, tunedBenchmark: null);

        AssertEx.False(deltas.AccuracyAvailable, "Errors on one side are no evidence the other side improved.");
        AssertEx.Equal(ComparisonReportService.NothingJudgedReason, deltas.UnavailableReason!);
        AssertEx.Equal(expected: 0, deltas.JudgedCount);
        AssertEx.Equal(expected: 0d, deltas.AccuracyDelta);
        AssertEx.Equal(expected: 2, deltas.BaseErroredCount);
    }

    [Test]
    public async Task Create_WithErroredSamples_IsAllowedAndReportsThem()
    {
        // An errored sample is attempted, so the evaluation is complete; the report shows the errors rather than refusing.
        var membership = Membership([SampleId(1), SampleId(2)]);
        var baseEvaluation = Evaluation("base-model", membership, [Verdict(1, "tool-call", passed: true), Errored(2, "tool-call")]);
        var tunedEvaluation = Evaluation("tuned-model", membership, [Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: true)]);
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.GetAsync(baseEvaluation.Id, Arg.Any<CancellationToken>()).Returns(baseEvaluation);
        _ = evaluations.GetAsync(tunedEvaluation.Id, Arg.Any<CancellationToken>()).Returns(tunedEvaluation);
        TrainingComparisonInput? captured = null;
        _ = evaluations.CreateComparisonAsync(Arg.Do<TrainingComparisonInput>(input => captured = input), Arg.Any<CancellationToken>())
                       .Returns(callInfo => Report(callInfo.Arg<TrainingComparisonInput>()));
        var service = new ComparisonReportService(evaluations, Substitute.For<ITrainingRunStore>(), Substitute.For<IBenchmarkRunStore>());

        _ = await service.CreateAsync(new CreateComparisonCommand
        {
            Name = "base vs tuned",
            BaseEvaluationRunId = baseEvaluation.Id,
            TunedEvaluationRunId = tunedEvaluation.Id
        });

        var stored = AssertEx.NotNull(JsonSerializer.Deserialize<TrainingComparisonDeltasV1>(AssertEx.NotNull(captured).DeltasJson.Span, TrainingJson.Options));
        AssertEx.Equal(expected: 1, stored.BaseErroredCount);
        AssertEx.Equal(expected: 1, stored.JudgedCount);
        AssertEx.Equal(expected: 0d, stored.AccuracyDelta);
    }

    [Test]
    public async Task Create_WhenTheTwoSidesFrozeDifferentDatasetVersions_IsRejected()
    {
        var membership = Membership([SampleId(1), SampleId(2)]);
        var drifted = membership with
        {
            DatasetContentFingerprint = "v1:" + new string('b', count: 64)
        };

        var rejection = await AssertRejectedAsync(membership, drifted);
        AssertEx.Contains(rejection.Message, "content fingerprints differ");
    }

    [Test]
    public async Task Create_WhenTheTwoSidesWereScoredUnderDifferentScorerVersions_IsRejected()
    {
        // Same freeze, same hold-out: only the rules differ. The base side predates the version stamp (reads as 1).
        var membership = Membership([SampleId(1), SampleId(2)]);
        var current = CompleteVerdicts(membership).Select(entry => new TrainingEvaluationResultEntry
        {
            SampleId = entry.SampleId,
            Kind = entry.Kind,
            Passed = entry.Passed,
            ScoredBy = entry.ScoredBy,
            ScorerVersion = EvaluationScorer.Version
        }).ToArray();

        var rejection = await AssertRejectedAsync(Evaluation("base-model", membership, CompleteVerdicts(membership)),
            Evaluation("tuned-model", membership, current));

        AssertEx.Equal(ComparisonReportService.ScorerVersionMismatchMessage, rejection.Message);
    }

    [Test]
    public async Task Create_WhenTheTwoSidesScoredDifferentHoldoutSamples_IsRejected()
    {
        var membership = Membership([SampleId(1), SampleId(2)]);

        // Same dataset, same fingerprint, different hold-out set — the delta would read as a real improvement.
        var other = membership with
        {
            HoldoutSampleIds = [SampleId(1), SampleId(3)]
        };

        var rejection = await AssertRejectedAsync(membership, other);
        AssertEx.Contains(rejection.Message, "different hold-out samples");
    }

    [Test]
    public async Task Create_WhenAMembershipCannotBeRead_IsRejected()
    {
        var membership = Membership([SampleId(1)]);
        var baseEvaluation = Evaluation("base-model", membership, [Verdict(1, "tool-call", passed: true)]);
        var tunedEvaluation = Evaluation("tuned-model", membership, [Verdict(1, "tool-call", passed: true)]) with
        {
            MembershipJson = "not json"u8.ToArray()
        };

        var rejection = await AssertRejectedAsync(baseEvaluation, tunedEvaluation);
        AssertEx.Contains(rejection.Message, "could not be read");
    }

    [Test]
    [Arguments(TrainingEvaluationStatus.Queued, TrainingWorkStatus.Queued, 0)]
    [Arguments(TrainingEvaluationStatus.Running, TrainingWorkStatus.Running, 1)]
    [Arguments(TrainingEvaluationStatus.Failed, TrainingWorkStatus.Failed, 2)]
    public async Task Create_WhenAnEvaluationIsNotSuccessfullyComplete_IsRejected(TrainingEvaluationStatus status,
        TrainingWorkStatus workStatus,
        int scoredCount)
    {
        var membership = Membership([SampleId(1), SampleId(2)]);
        var baseEvaluation = Evaluation("base-model",
            membership,
            [Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: true)]);
        var tunedEvaluation = Evaluation("tuned-model",
                membership,
                [Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: true)]) with
            {
                Status = status,
                WorkStatus = workStatus,
                ScoredCount = scoredCount
            };

        var rejection = await AssertRejectedAsync(baseEvaluation, tunedEvaluation);

        AssertEx.Contains(rejection.Message, "successfully scored every frozen hold-out sample");
    }

    [Test]
    public async Task Create_WhenSucceededCountersClaimCompletionButResultsArePartial_IsRejected()
    {
        var membership = Membership([SampleId(1), SampleId(2)]);
        var baseEvaluation = Evaluation("base-model",
            membership,
            [Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: true)]);
        var tunedEvaluation = Evaluation("tuned-model", membership, [Verdict(1, "tool-call", passed: true)]) with
        {
            ScoredCount = 2
        };

        var rejection = await AssertRejectedAsync(baseEvaluation, tunedEvaluation);

        AssertEx.Contains(rejection.Message, "successfully scored every frozen hold-out sample");
    }

    [Test]
    public async Task Create_WhenTheMembershipsMatchButTheRunsDiffer_IsRejected()
    {
        var membership = Membership([SampleId(1), SampleId(2)]);
        var baseEvaluation = Evaluation("base-model", membership, [Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: false)]);

        var reordered = membership with
        {
            TrainingRunId = Guid.NewGuid(),
            HoldoutSampleIds = [SampleId(2), SampleId(1)]
        };
        var tunedEvaluation = Evaluation("tuned-model", reordered, [Verdict(1, "tool-call", passed: true), Verdict(2, "tool-call", passed: true)]);

        var rejection = await AssertRejectedAsync(baseEvaluation, tunedEvaluation);

        AssertEx.Contains(rejection.Message, "training run", StringComparison.OrdinalIgnoreCase);
    }

    [Test]
    public async Task Create_DerivesRunFromValidatedEvaluationsInsteadOfCallerAssociation()
    {
        var membership = Membership([SampleId(1)]);
        var baseEvaluation = Evaluation("base-model", membership, CompleteVerdicts(membership));
        var tunedEvaluation = Evaluation("tuned-model", membership, CompleteVerdicts(membership));
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.GetAsync(baseEvaluation.Id, Arg.Any<CancellationToken>()).Returns(baseEvaluation);
        _ = evaluations.GetAsync(tunedEvaluation.Id, Arg.Any<CancellationToken>()).Returns(tunedEvaluation);
        _ = evaluations.CreateComparisonAsync(Arg.Any<TrainingComparisonInput>(), Arg.Any<CancellationToken>())
                       .Returns(callInfo => Report(callInfo.Arg<TrainingComparisonInput>()));
        var service = new ComparisonReportService(evaluations, Substitute.For<ITrainingRunStore>(), Substitute.For<IBenchmarkRunStore>());

        var report = await service.CreateAsync(new CreateComparisonCommand
        {
            Name = "derived-run",
            BaseEvaluationRunId = baseEvaluation.Id,
            TunedEvaluationRunId = tunedEvaluation.Id,
            TrainingRunId = Guid.NewGuid()
        });

        AssertEx.Equal(membership.TrainingRunId, report.TrainingRunId);
    }

    [Test]
    public async Task Create_WhenAPairedBenchmarkRunIsMissing_IsRejected()
    {
        var membership = Membership([SampleId(1)]);
        var baseEvaluation = Evaluation("base-model", membership, [Verdict(1, "tool-call", passed: true)]);
        var tunedEvaluation = Evaluation("tuned-model", membership, [Verdict(1, "tool-call", passed: true)]);
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.GetAsync(baseEvaluation.Id, Arg.Any<CancellationToken>()).Returns(baseEvaluation);
        _ = evaluations.GetAsync(tunedEvaluation.Id, Arg.Any<CancellationToken>()).Returns(tunedEvaluation);
        var benchmarks = Substitute.For<IBenchmarkRunStore>();
        _ = benchmarks.GetRunAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((BenchmarkRunRecord?)null);

        var service = new ComparisonReportService(evaluations, Substitute.For<ITrainingRunStore>(), benchmarks);

        _ = await AssertEx.ThrowsAsync<EvaluationRejectedException>(() => service.CreateAsync(new CreateComparisonCommand
            {
                Name = "paired",
                BaseEvaluationRunId = baseEvaluation.Id,
                TunedEvaluationRunId = tunedEvaluation.Id,
                BaseBenchmarkRunId = Guid.NewGuid()
            }),
            "A pairing is validated to exist before it is bound.");
        _ = await evaluations.DidNotReceiveWithAnyArgs().CreateComparisonAsync(default!, default);
    }

    [Test]
    public async Task Suggest_ReadsTheRunsLineage_AndNamesWhatIsMissing()
    {
        var runId = Guid.NewGuid();
        var runs = Substitute.For<ITrainingRunStore>();
        _ = runs.GetAsync(runId, Arg.Any<CancellationToken>()).Returns(Run(runId, linkedModelName: "base-model"));
        _ = runs.ListArtifactsAsync(runId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<TrainingArtifactRecord>>([Artifact(runId, completed: false)]);
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.ListAsync(runId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<TrainingEvaluationRecord>>([]);

        var service = new ComparisonReportService(evaluations, runs, Substitute.For<IBenchmarkRunStore>());
        var unpromoted = await service.SuggestAsync(runId);

        AssertEx.Equal("base-model", unpromoted.BaseModelName!);
        AssertEx.Null(unpromoted.TunedModelName, "An incomplete export is not a staged evaluation target.");
        AssertEx.Null(unpromoted.TunedArtifactId);
        AssertEx.NotNull(unpromoted.UnavailableReason);

        // Complete the staged artifact and match its evaluation by immutable source-artifact identity.
        var staged = Artifact(runId, completed: true);
        _ = runs.ListArtifactsAsync(runId, Arg.Any<CancellationToken>())
                .Returns<IReadOnlyList<TrainingArtifactRecord>>([staged]);
        // Named like the installed base on purpose: a side is its target, never a name match alone.
        var tuned = Evaluation("base-model", Membership([SampleId(1)]), [Verdict(1, "tool-call", passed: true)]) with
        {
            TargetKind = EvaluationModelTargetKind.StagedTrainingArtifact,
            SourceArtifactId = staged.Id
        };
        _ = evaluations.ListAsync(runId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<TrainingEvaluationRecord>>([tuned]);

        var complete = await service.SuggestAsync(runId);

        AssertEx.Equal("tuned-model.gguf", complete.TunedModelName!);
        AssertEx.Equal(staged.Id, complete.TunedArtifactId!.Value, "a tuned evaluation is created with the artifact's id, not its name");
        AssertEx.Equal(tuned.Id, complete.TunedEvaluationRunId!.Value);
        AssertEx.Null(complete.BaseEvaluationRunId, "The base has not been evaluated yet; the tuned row sharing its name is no base evaluation.");
        AssertEx.Null(complete.UnavailableReason, "With both sides nameable there is nothing to warn about.");
    }

    [Test]
    public async Task Suggest_WhenTheRunHasNoInstalledBase_SaysTheToolCallMatchComparisonIsUnavailable()
    {
        var runId = Guid.NewGuid();
        var runs = Substitute.For<ITrainingRunStore>();
        _ = runs.GetAsync(runId, Arg.Any<CancellationToken>()).Returns(Run(runId, linkedModelName: null));
        _ = runs.ListArtifactsAsync(runId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<TrainingArtifactRecord>>([]);
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.ListAsync(runId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<TrainingEvaluationRecord>>([]);

        var service = new ComparisonReportService(evaluations, runs, Substitute.For<IBenchmarkRunStore>());
        var suggestion = await service.SuggestAsync(runId);

        AssertEx.Null(suggestion.BaseModelName);
        AssertEx.True(suggestion.UnavailableReason!.Contains("tool-call match comparison is unavailable", StringComparison.Ordinal));
    }

    [Test]
    public async Task Delete_WhenComparisonIsInArtifactQualityHistory_IsRejectedAndAuditRetained()
    {
        var runId = Guid.NewGuid();
        var historicalComparisonId = Guid.NewGuid();
        var currentComparisonId = Guid.NewGuid();
        var wrongStoredRunId = Guid.NewGuid();
        var membership = Membership([SampleId(1)]) with
        {
            TrainingRunId = runId
        };
        var baseEvaluation = Evaluation("base", membership, CompleteVerdicts(membership));
        var tunedEvaluation = Evaluation("tuned", membership, CompleteVerdicts(membership));
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.GetComparisonAsync(historicalComparisonId, Arg.Any<CancellationToken>()).Returns(new TrainingComparisonRecord
        {
            Id = historicalComparisonId,
            Name = "historical",
            BaseEvaluationRunId = baseEvaluation.Id,
            TunedEvaluationRunId = tunedEvaluation.Id,
            BaseBenchmarkRunId = null,
            TunedBenchmarkRunId = null,
            TrainingRunId = wrongStoredRunId,
            DeltasJson = "{}"u8.ToArray(),
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        });
        _ = evaluations.GetAsync(baseEvaluation.Id, Arg.Any<CancellationToken>()).Returns(baseEvaluation);
        _ = evaluations.GetAsync(tunedEvaluation.Id, Arg.Any<CancellationToken>()).Returns(tunedEvaluation);
        var runs = Substitute.For<ITrainingRunStore>();
        var artifact = Artifact(runId, completed: true) with
        {
            QualityComparisonId = currentComparisonId,
            QualityDecisionJson = JsonSerializer.SerializeToUtf8Bytes(new ArtifactQualityDecisionV1
            {
                ArtifactId = Guid.NewGuid(),
                ArtifactSha256 = new string('a', 64),
                ComparisonId = currentComparisonId,
                Outcome = ArtifactQualityOutcome.Pending,
                History =
                [
                    new ArtifactQualityDecisionAuditV1
                    {
                        ComparisonId = historicalComparisonId,
                        Outcome = ArtifactQualityOutcome.Passed
                    }
                ]
            }, TrainingJson.Options)
        };
        _ = runs.ListArtifactsAsync(runId, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<TrainingArtifactRecord>>([artifact]);
        var service = new ComparisonReportService(evaluations, runs, Substitute.For<IBenchmarkRunStore>());

        _ = await AssertEx.ThrowsAsync<EvaluationRejectedException>(() => service.DeleteAsync(historicalComparisonId, expectedVersion: 1));

        _ = evaluations.DidNotReceiveWithAnyArgs().DeleteComparisonAsync(Guid.Empty, default, default);
    }

    private static Task<EvaluationRejectedException> AssertRejectedAsync(TrainingEvaluationMembershipV1 baseMembership,
        TrainingEvaluationMembershipV1 tunedMembership) =>
        AssertRejectedAsync(Evaluation("base-model", baseMembership, CompleteVerdicts(baseMembership)),
            Evaluation("tuned-model", tunedMembership, CompleteVerdicts(tunedMembership)));

    private static IReadOnlyList<TrainingEvaluationResultEntry> CompleteVerdicts(TrainingEvaluationMembershipV1 membership) =>
        membership.HoldoutSampleIds.Select(sampleId => new TrainingEvaluationResultEntry
        {
            SampleId = sampleId,
            Kind = "tool-call",
            Passed = true,
            ScoredBy = "deterministic"
        }).ToArray();

    /// <summary>A refused comparison must also persist nothing — a stored report is what later reads are trusted from.</summary>
    private static async Task<EvaluationRejectedException> AssertRejectedAsync(TrainingEvaluationRecord baseEvaluation,
        TrainingEvaluationRecord tunedEvaluation)
    {
        var evaluations = Substitute.For<ITrainingEvaluationStore>();
        _ = evaluations.GetAsync(baseEvaluation.Id, Arg.Any<CancellationToken>()).Returns(baseEvaluation);
        _ = evaluations.GetAsync(tunedEvaluation.Id, Arg.Any<CancellationToken>()).Returns(tunedEvaluation);

        var service = new ComparisonReportService(evaluations, Substitute.For<ITrainingRunStore>(), Substitute.For<IBenchmarkRunStore>());
        var rejection = await AssertEx.ThrowsAsync<EvaluationRejectedException>(() => service.CreateAsync(new CreateComparisonCommand
            {
                Name = "mismatched",
                BaseEvaluationRunId = baseEvaluation.Id,
                TunedEvaluationRunId = tunedEvaluation.Id
            }),
            "Two sides that did not score the same hold-out set must be refused, not silently subtracted.");
        _ = await evaluations.DidNotReceiveWithAnyArgs().CreateComparisonAsync(default!, default);
        return rejection;
    }

    private static Guid SampleId(int index) =>
        new($"00000000-0000-0000-0000-{index:D12}");

    private static TrainingEvaluationMembershipV1 Membership(IReadOnlyList<Guid> sampleIds) =>
        new()
        {
            TrainingRunId = Guid.NewGuid(),
            FreezeId = Guid.NewGuid(),
            DatasetId = DatasetId,
            DatasetContentFingerprint = "v1:" + new string('a', count: 64),
            HoldoutSampleIds = sampleIds
        };

    private static TrainingEvaluationResultEntry Verdict(int index, string kind, bool passed) =>
        new()
        {
            SampleId = SampleId(index),
            Kind = kind,
            Passed = passed,
            ScoredBy = "deterministic"
        };

    private static TrainingEvaluationResultEntry Errored(int index, string kind) =>
        new()
        {
            SampleId = SampleId(index),
            Kind = kind,
            Passed = false,
            Errored = true,
            ScoredBy = "deterministic"
        };

    private static TrainingEvaluationRecord Evaluation(string modelName,
        TrainingEvaluationMembershipV1 membership,
        IReadOnlyList<TrainingEvaluationResultEntry> entries) =>
        new()
        {
            Id = Guid.NewGuid(),
            TrainingRunId = membership.TrainingRunId,
            ComparisonId = null,
            ModelName = modelName,
            ModelContentFingerprint = null,
            DatasetId = DatasetId,
            DatasetContentFingerprint = membership.DatasetContentFingerprint,
            MembershipJson = JsonSerializer.SerializeToUtf8Bytes(membership, TrainingJson.Options),
            Status = TrainingEvaluationStatus.Succeeded,
            ResultsJson = entries.Count == 0 ? null : TrainingEvaluationResults.Write(entries),
            TotalCount = membership.HoldoutSampleIds.Count,
            ScoredCount = entries.Count,
            PassedCount = entries.Count(entry => entry.Passed),
            PerKindJson = TrainingEvaluationResults.WriteTally(TrainingEvaluationResults.Tally(entries)),
            ErrorMessage = null,
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1,
            WorkStatus = TrainingWorkStatus.Succeeded
        };

    private static TrainingComparisonRecord Report(TrainingComparisonInput input) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = input.Name,
            BaseEvaluationRunId = input.BaseEvaluationRunId,
            TunedEvaluationRunId = input.TunedEvaluationRunId,
            BaseBenchmarkRunId = input.BaseBenchmarkRunId,
            TunedBenchmarkRunId = input.TunedBenchmarkRunId,
            TrainingRunId = input.TrainingRunId,
            DeltasJson = input.DeltasJson,
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };

    private static TrainingRunRecord Run(Guid runId, string? linkedModelName) =>
        new()
        {
            Id = runId,
            DatasetId = DatasetId,
            DatasetContentFingerprint = "v1:" + new string('a', count: 64),
            DatasetRevision = 1,
            FreezeJson = JsonSerializer.SerializeToUtf8Bytes(new TrainingRunFreezeV1(), TrainingJson.Options),
            BaseArtifactId = Guid.NewGuid(),
            LinkedInstalledModelName = linkedModelName,
            LinkedModelContentFingerprint = null,
            OptionsJson = JsonSerializer.SerializeToUtf8Bytes(new TrainingRunOptionsV1(), TrainingJson.Options),
            LicenseConfirmationJson = null,
            Status = TrainingRunStatus.Succeeded,
            ProgressJson = null,
            LogTail = null,
            LaunchReceiptJson = null,
            ErrorMessage = null,
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1,
            WorkStatus = TrainingWorkStatus.Succeeded,
            WorkErrorMessage = null
        };

    private static TrainingArtifactRecord Artifact(Guid runId, bool completed) =>
        new()
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            Kind = TrainingArtifactKind.AdapterGguf,
            Path = "tuned-model.gguf",
            Sha256 = completed ? new string('a', count: 64) : null,
            SizeBytes = 0,
            SmokeState = TrainingArtifactSmokeState.Passed,
            SmokeReason = null,
            CommittedModelName = null,
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };
}
