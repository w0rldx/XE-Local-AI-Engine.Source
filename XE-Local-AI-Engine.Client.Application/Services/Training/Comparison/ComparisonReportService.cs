namespace XE_Local_AI_Engine.Client.Services.Training.Comparison;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;
using XE_Local_AI_Engine.Client.Services.Training.Export;

/// <summary>
///     Builds and reads comparison reports. The deltas are computed once at creation and stored, but
///     <see cref="ComputeDeltas" /> stays a pure function of the two evaluation records so the same numbers can be
///     recomputed from storage and checked against what was stored.
/// </summary>
public sealed class ComparisonReportService
{
    internal const string ScorerVersionMismatchMessage =
        "The two evaluations were scored under different versions of the scoring rules, so their tool-call match rates cannot be subtracted. Re-run the older evaluation.";

    internal const string NothingScoredReason = "One of the two evaluations scored no samples.";

    internal const string NothingJudgedReason =
        "No sample was judged on both sides: every sample errored at the model provider on at least one side.";

    private readonly IBenchmarkRunStore _benchmarks;
    private readonly ITrainingEvaluationStore _evaluations;
    private readonly ITrainingRunStore _runs;

    public ComparisonReportService(ITrainingEvaluationStore evaluations,
        ITrainingRunStore runs,
        IBenchmarkRunStore benchmarks)
    {
        ArgumentNullException.ThrowIfNull(benchmarks);
        ArgumentNullException.ThrowIfNull(evaluations);
        ArgumentNullException.ThrowIfNull(runs);
        _benchmarks = benchmarks;
        _evaluations = evaluations;
        _runs = runs;
    }

    public async Task<TrainingComparisonRecord> CreateAsync(CreateComparisonCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new EvaluationRejectedException("A comparison report needs a name.");
        }

        var baseEvaluation = await _evaluations.GetAsync(command.BaseEvaluationRunId, cancellationToken)
                             ?? throw new EvaluationRejectedException("The base evaluation run was not found.");
        var tunedEvaluation = await _evaluations.GetAsync(command.TunedEvaluationRunId, cancellationToken)
                              ?? throw new EvaluationRejectedException("The tuned evaluation run was not found.");

        EnsureSuccessfullyComplete(baseEvaluation, "base");
        EnsureSuccessfullyComplete(tunedEvaluation, "tuned");
        var trainingRunId = EnsureComparable(baseEvaluation, tunedEvaluation);

        var baseBenchmark = await RequireBenchmarkAsync(command.BaseBenchmarkRunId, cancellationToken);
        var tunedBenchmark = await RequireBenchmarkAsync(command.TunedBenchmarkRunId, cancellationToken);

        var deltas = ComputeDeltas(baseEvaluation, tunedEvaluation, baseBenchmark, tunedBenchmark);
        return await _evaluations.CreateComparisonAsync(new TrainingComparisonInput
            {
                Name = command.Name.Trim(),
                BaseEvaluationRunId = baseEvaluation.Id,
                TunedEvaluationRunId = tunedEvaluation.Id,
                DeltasJson = JsonSerializer.SerializeToUtf8Bytes(deltas, TrainingJson.Options),
                BaseBenchmarkRunId = command.BaseBenchmarkRunId,
                TunedBenchmarkRunId = command.TunedBenchmarkRunId,
                TrainingRunId = trainingRunId
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<TrainingComparisonRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        _evaluations.ListComparisonsAsync(cancellationToken);

    /// <exception cref="TrainingNotFoundException">No comparison carries <paramref name="comparisonId" />.</exception>
    public async Task<TrainingComparisonRecord> GetAsync(Guid comparisonId, CancellationToken cancellationToken = default) =>
        await _evaluations.GetComparisonAsync(comparisonId, cancellationToken) ?? throw new TrainingNotFoundException("The comparison report was not found.");

    public async Task DeleteAsync(Guid comparisonId, long expectedVersion, CancellationToken cancellationToken = default)
    {
        var comparison = await _evaluations.GetComparisonAsync(comparisonId, cancellationToken);
        if (comparison is not null)
        {
            var baseEvaluation = await _evaluations.GetAsync(comparison.BaseEvaluationRunId, cancellationToken);
            var tunedEvaluation = await _evaluations.GetAsync(comparison.TunedEvaluationRunId, cancellationToken);
            var possibleRunIds = new[]
                                 {
                                     comparison.TrainingRunId,
                                     baseEvaluation?.TrainingRunId,
                                     tunedEvaluation?.TrainingRunId
                                 }
                                 .OfType<Guid>()
                                 .Distinct();
            foreach (var runId in possibleRunIds)
            {
                var artifacts = await _runs.ListArtifactsAsync(runId, cancellationToken);
                if (artifacts.Select(ArtifactQualityService.ReadDecision)
                             .Where(static decision => decision is not null)
                             .Any(decision => decision!.History.Any(item => item.ComparisonId == comparisonId)))
                {
                    throw new EvaluationRejectedException("A comparison retained in artifact quality audit history cannot be deleted.");
                }
            }
        }

        await _evaluations.DeleteComparisonAsync(comparisonId, expectedVersion, cancellationToken);
    }

    /// <summary>
    ///     What a create dialog should pre-fill for one training run: the two model names its lineage implies, and the
    ///     evaluations that already exist for them.
    /// </summary>
    public async Task<ComparisonSuggestion> SuggestAsync(Guid trainingRunId, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(trainingRunId, cancellationToken)
                  ?? throw new EvaluationRejectedException("The training run was not found.");

        var artifacts = await _runs.ListArtifactsAsync(trainingRunId, cancellationToken);
        var tunedArtifact = artifacts.FirstOrDefault(artifact => artifact.Kind != TrainingArtifactKind.HfAdapterDir
                                                                 && artifact.DiscardedAtUtc is null
                                                                 && !string.IsNullOrWhiteSpace(artifact.Sha256));
        var tunedModelName = tunedArtifact is null ? null : Path.GetFileName(tunedArtifact.Path);
        var existing = await _evaluations.ListAsync(trainingRunId, cancellationToken);

        // Matched by model name rather than by a stored "side" flag: the side an evaluation is on IS which model it
        // scored, and one stored flag that disagreed with the model name would be a second truth to keep in sync.
        var baseEvaluation = existing.FirstOrDefault(item => item.TargetKind == EvaluationModelTargetKind.InstalledModel
                                                             && Matches(item.ModelName, run.LinkedInstalledModelName));
        var tunedEvaluation = existing.FirstOrDefault(item => item.TargetKind == EvaluationModelTargetKind.StagedTrainingArtifact
                                                              && item.SourceArtifactId == tunedArtifact?.Id);

        var reason = UnavailableReason(run.LinkedInstalledModelName, tunedModelName);
        return new ComparisonSuggestion
        {
            TrainingRunId = trainingRunId,
            BaseModelName = run.LinkedInstalledModelName,
            TunedModelName = tunedModelName,
            TunedArtifactId = tunedArtifact?.Id,
            BaseEvaluationRunId = baseEvaluation?.Id,
            TunedEvaluationRunId = tunedEvaluation?.Id,
            UnavailableReason = reason
        };
    }

    /// <summary>
    ///     The precondition a delta rests on: both sides scored the SAME hold-out samples, of the same version of the
    ///     same dataset.
    /// </summary>
    /// <remarks>
    ///     Subtracting two accuracies measured over different sample sets produces a number that looks exactly like a
    ///     real improvement, so this is refused rather than reported.
    /// </remarks>
    private static Guid EnsureComparable(TrainingEvaluationRecord baseEvaluation, TrainingEvaluationRecord tunedEvaluation)
    {
        var left = ReadMembership(baseEvaluation, "base");
        var right = ReadMembership(tunedEvaluation, "tuned");

        if (baseEvaluation.TrainingRunId is not { } trainingRunId
            || tunedEvaluation.TrainingRunId != trainingRunId
            || left.TrainingRunId != trainingRunId
            || right.TrainingRunId != trainingRunId)
        {
            throw new EvaluationRejectedException("Both evaluations must belong to the same training run and frozen run lineage.");
        }

        if (left.DatasetId != right.DatasetId)
        {
            throw new EvaluationRejectedException("The two evaluations scored different datasets, so their tool-call match rates cannot be subtracted. Evaluate both models against one dataset.");
        }

        if (!string.Equals(left.DatasetContentFingerprint, right.DatasetContentFingerprint, StringComparison.Ordinal))
        {
            throw new EvaluationRejectedException(
                "The two evaluations scored different versions of the dataset — their content fingerprints differ, so the dataset changed between them. Re-evaluate both models against one freeze.");
        }

        // Order-insensitive: scoring walks the frozen order, but two freezes of one set are still the same hold-out.
        if (!left.HoldoutSampleIds.ToHashSet().SetEquals(right.HoldoutSampleIds))
        {
            throw new EvaluationRejectedException(
                "The two evaluations scored different hold-out samples, so their tool-call match rates are not comparable. Both sides must come from the same freeze.");
        }

        if (!EvaluationScorer.SameScorerVersion(baseEvaluation, tunedEvaluation))
        {
            throw new EvaluationRejectedException(ScorerVersionMismatchMessage);
        }

        return trainingRunId;
    }

    private static void EnsureSuccessfullyComplete(TrainingEvaluationRecord evaluation, string side)
    {
        var membership = ReadMembership(evaluation, side);
        var entries = TrainingEvaluationResults.Read(evaluation.ResultsJson);
        var resultIds = entries.Select(entry => entry.SampleId).ToHashSet();
        var fullyScored = evaluation.Status == TrainingEvaluationStatus.Succeeded
                          && evaluation.WorkStatus == TrainingWorkStatus.Succeeded
                          && evaluation.TotalCount > 0
                          && evaluation.ScoredCount == evaluation.TotalCount
                          && evaluation.PassedCount == entries.Count(entry => entry.Passed)
                          && entries.Count == evaluation.TotalCount
                          && resultIds.Count == entries.Count
                          && resultIds.SetEquals(membership.HoldoutSampleIds);
        if (!fullyScored)
        {
            throw new EvaluationRejectedException($"The {side} evaluation must have successfully scored every frozen hold-out sample before it can be compared.");
        }
    }

    private static TrainingEvaluationMembershipV1 ReadMembership(TrainingEvaluationRecord evaluation, string side)
    {
        try
        {
            return JsonSerializer.Deserialize<TrainingEvaluationMembershipV1>(evaluation.MembershipJson.Span, TrainingJson.Options)
                   ?? throw new EvaluationRejectedException(UnreadableMembership(side));
        }
        catch (JsonException exception)
        {
            // An unreadable membership cannot be shown to match the other side, and a comparison that cannot prove its
            // own precondition must refuse rather than assume it.
            throw new EvaluationRejectedException(UnreadableMembership(side), exception);
        }
    }

    private static string UnreadableMembership(string side) =>
        $"The {side} evaluation's frozen hold-out membership could not be read, so the two sides cannot be shown to be comparable.";

    /// <summary>Which half of the lineage is missing, if either — the two ways a suggestion cannot be completed.</summary>
    private static string? UnavailableReason(string? baseModelName, string? tunedModelName)
    {
        if (baseModelName is null)
        {
            return "This run was not started from an installed model, so its base cannot be evaluated; the tool-call match comparison is unavailable.";
        }

        return tunedModelName is null
            ? "No completed staged GGUF exists for this run yet, so there is no tuned artifact to evaluate."
            : null;
    }

    /// <summary>
    ///     The whole comparison, as a pure function of what is persisted. Kept static and dependency-free so the
    ///     reproducibility test can rerun it against records read back from storage.
    /// </summary>
    internal static TrainingComparisonDeltasV1 ComputeDeltas(TrainingEvaluationRecord baseEvaluation,
        TrainingEvaluationRecord tunedEvaluation,
        BenchmarkRunRecord? baseBenchmark,
        BenchmarkRunRecord? tunedBenchmark)
    {
        ArgumentNullException.ThrowIfNull(baseEvaluation);
        ArgumentNullException.ThrowIfNull(tunedEvaluation);

        var baseEntries = TrainingEvaluationResults.Read(baseEvaluation.ResultsJson);
        var tunedEntries = TrainingEvaluationResults.Read(tunedEvaluation.ResultsJson);
        var baseTally = TrainingEvaluationResults.Tally(baseEntries);
        var tunedTally = TrainingEvaluationResults.Tally(tunedEntries);

        // Only samples judged on BOTH sides count: an error says nothing about the model, and dropping it from one side
        // alone would compare two sample sets. Both sides replay one corpus, so the base entry's kind is the sample's.
        var tunedJudged = tunedEntries.Where(static entry => !entry.Errored)
                                      .DistinctBy(static entry => entry.SampleId)
                                      .ToDictionary(static entry => entry.SampleId);
        var pairs = baseEntries.Where(static entry => !entry.Errored)
                               .DistinctBy(static entry => entry.SampleId)
                               .Where(entry => tunedJudged.ContainsKey(entry.SampleId))
                               .Select(entry => new JudgedPair
                               {
                                   Kind = TrainingEvaluationResults.KindOf(entry),
                                   BasePassed = entry.Passed,
                                   TunedPassed = tunedJudged[entry.SampleId].Passed
                               })
                               .ToArray();
        var baseAccuracy = Accuracy(pairs.Count(static pair => pair.BasePassed), pairs.Length);
        var tunedAccuracy = Accuracy(pairs.Count(static pair => pair.TunedPassed), pairs.Length);
        var available = pairs.Length > 0;

        var perKind = baseTally.Keys.Union(tunedTally.Keys, StringComparer.Ordinal)
                               .OrderBy(kind => kind, StringComparer.Ordinal)
                               .Select(kind =>
                               {
                                   var left = baseTally.TryGetValue(kind, out var found) ? found : new TrainingEvaluationKindTally(0, 0);
                                   var right = tunedTally.TryGetValue(kind, out var other) ? other : new TrainingEvaluationKindTally(0, 0);
                                   var judged = pairs.Where(pair => string.Equals(pair.Kind, kind, StringComparison.Ordinal)).ToArray();
                                   var leftAccuracy = Accuracy(judged.Count(static pair => pair.BasePassed), judged.Length);
                                   var rightAccuracy = Accuracy(judged.Count(static pair => pair.TunedPassed), judged.Length);
                                   return new ComparisonKindDeltaV1
                                   {
                                       Kind = kind,
                                       BaseTotal = left.Total,
                                       BasePassed = left.Passed,
                                       BaseErrored = left.Errored,
                                       TunedTotal = right.Total,
                                       TunedPassed = right.Passed,
                                       TunedErrored = right.Errored,
                                       JudgedTotal = judged.Length,
                                       BaseAccuracy = leftAccuracy,
                                       TunedAccuracy = rightAccuracy,
                                       AccuracyDelta = rightAccuracy - leftAccuracy
                                   };
                               })
                               .ToArray();

        return new TrainingComparisonDeltasV1
        {
            BaseModelName = baseEvaluation.ModelName,
            TunedModelName = tunedEvaluation.ModelName,
            BaseScoredCount = baseEntries.Count,
            BasePassedCount = baseEntries.Count(static entry => entry.Passed),
            BaseErroredCount = baseEntries.Count(static entry => entry.Errored),
            TunedScoredCount = tunedEntries.Count,
            TunedPassedCount = tunedEntries.Count(static entry => entry.Passed),
            TunedErroredCount = tunedEntries.Count(static entry => entry.Errored),
            JudgedCount = pairs.Length,
            BaseAccuracy = baseAccuracy,
            TunedAccuracy = tunedAccuracy,
            AccuracyDelta = tunedAccuracy - baseAccuracy,
            PerKind = perKind,
            AccuracyAvailable = available,
            UnavailableReason = UnavailableAccuracyReason(available, baseEntries.Count, tunedEntries.Count),
            Benchmark = ComputeBenchmarkDelta(baseBenchmark, tunedBenchmark)
        };
    }

    private static string? UnavailableAccuracyReason(bool available, int baseScored, int tunedScored)
    {
        if (available)
        {
            return null;
        }

        return baseScored == 0 || tunedScored == 0 ? NothingScoredReason : NothingJudgedReason;
    }

    private static ComparisonBenchmarkDeltaV1? ComputeBenchmarkDelta(BenchmarkRunRecord? baseRun, BenchmarkRunRecord? tunedRun)
    {
        if (baseRun is null && tunedRun is null)
        {
            return null;
        }

        var baseJudge = ReadJudgeScore(baseRun);
        var tunedJudge = ReadJudgeScore(tunedRun);
        return new ComparisonBenchmarkDeltaV1
        {
            BaseTokensPerSecond = baseRun?.TokensPerSecond,
            TunedTokensPerSecond = tunedRun?.TokensPerSecond,
            TokensPerSecondDelta = Subtract(tunedRun?.TokensPerSecond, baseRun?.TokensPerSecond),
            BaseDurationMs = baseRun?.DurationMs,
            TunedDurationMs = tunedRun?.DurationMs,
            BaseUserScore = baseRun?.UserScore,
            TunedUserScore = tunedRun?.UserScore,
            UserScoreDelta = Subtract(tunedRun?.UserScore, baseRun?.UserScore),
            BaseJudgeScore = baseJudge,
            TunedJudgeScore = tunedJudge,
            JudgeScoreDelta = Subtract(tunedJudge, baseJudge)
        };
    }

    /// <summary>
    ///     The run's judge score, read from its current attempt. Plaintext and already 0..100 — the report never
    ///     decrypts and parses a verdict to find a number the store can sort by.
    /// </summary>
    private static int? ReadJudgeScore(BenchmarkRunRecord? run) =>
        run?.Judge?.Score;

    private static double Accuracy(int passed, int total) =>
        total == 0 ? 0d : (double)passed / total;

    private static double? Subtract(double? left, double? right) =>
        left is { } a && right is { } b ? a - b : null;

    private static int? Subtract(int? left, int? right) =>
        left is { } a && right is { } b ? a - b : null;

    private async Task<BenchmarkRunRecord?> RequireBenchmarkAsync(Guid? runId, CancellationToken cancellationToken)
    {
        if (runId is not { } id)
        {
            return null;
        }

        return await _benchmarks.GetRunAsync(id, cancellationToken)
               ?? throw new EvaluationRejectedException("The paired benchmark run was not found.");
    }

    private static bool Matches(string modelName, string? candidate) =>
        !string.IsNullOrWhiteSpace(candidate) && string.Equals(modelName, candidate, StringComparison.Ordinal);

    /// <summary>One sample judged on both sides.</summary>
    private sealed record JudgedPair
    {
        public required string Kind { get; init; }

        public required bool BasePassed { get; init; }

        public required bool TunedPassed { get; init; }
    }
}
