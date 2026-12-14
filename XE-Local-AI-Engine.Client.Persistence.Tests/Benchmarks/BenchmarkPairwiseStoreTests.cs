namespace XE_Local_AI_Engine.Client.Persistence.Tests.Benchmarks;

using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;

/// <summary>
///     The pairwise half of the store: enqueue, terminalize, publish, read. The two invariants worth stating are that
///     a fit is ONE row with ONE active pointer — so a crash cannot leave a ranking blended from two fits — and that
///     the ranking decides staleness from the fit row and the revision row alone, never by re-reading verdicts.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class BenchmarkPairwiseStoreTests : IDisposable
{
    private const string PolicyHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ExecutionKey = "exec-key-v1";
    private static readonly JsonSerializerOptions ScoreOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] PolicyBytes = Encoding.UTF8.GetBytes("{\"rubric\":\"v1\"}");
    private readonly INodeSqliteKeyHolder _keyHolder = new NullNodeSqliteKeyHolder();
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _keyHolder.Dispose();
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EnsureComparisons_RejectsARuntimeResolvedBeforeThePolicyOrGenerationChanged(bool newPolicy)
    {
        await using var context = await CreateSchemaAsync("changed-policy.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        var slots = Slots(runs);
        if (newPolicy)
        {
            _ = await store.ActivateJudgePolicyAsync(project.Id, project.Version, "{\"version\":2}"u8.ToArray(), new string('a', 64));
        }
        else
        {
            _ = await store.BeginProjectRejudgeAsync(project.Id, project.Version);
        }

        AssertEx.Equal(expected: 0, await store.EnsureComparisonsAsync(revision, slots, Runtime(), null));
        AssertEx.Empty((await store.GetPairwiseCohortAsync(project.Id)).Comparisons);
        AssertEx.Null(await store.ClaimNextAsync());
    }

    [Test]
    public async Task EnsureComparisonsAsync_CreatesBothOrdersOfEverySlot_AndBumpsTheComparisonSetVersion()
    {
        await using var context = await CreateSchemaAsync("ensure-pairs.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 3);

        var created = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);

        AssertEx.Equal(expected: 6, created, "Three runs make three unordered pairs, and every pair is judged both ways round.");
        var cohort = await store.GetPairwiseCohortAsync(project.Id);
        AssertEx.Equal(expected: 6, cohort.Comparisons.Count);
        AssertEx.True(cohort.Comparisons.All(static comparison => comparison.RunAId.CompareTo(comparison.RunBId) < 0),
            "Every stored pair is in canonical order — the CHECK enforces it, and the planner must already agree.");
        AssertEx.Equal(expected: 1, cohort.ComparisonSetVersion, "Creating a cohort moves the set version exactly once.");
        AssertEx.Equal<Guid?>(revision.Id, cohort.PolicyRevisionId);

        // A second pass has nothing to add: the live-slot filter already covers every slot.
        AssertEx.Equal(expected: 0, await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null));
        AssertEx.Equal(expected: 1, (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion,
            "An idempotent pass must not move the set version either.");
    }

    [Test]
    public async Task EnsureComparisonsAsync_AfterAFailedComparison_ReEnqueuesThatSlotAtTheNextAttemptSequence()
    {
        await using var context = await CreateSchemaAsync("ensure-pairs-retry.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);

        var claimed = await ClaimComparisonAsync(store);
        await store.MarkComparisonFailedAsync(claimed.QueueSequence, claimed.Version, "the judge invocation failed");

        var created = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);

        AssertEx.Equal(expected: 1, created, "A terminal-failed slot is free again — that is what the status-filtered live index is for.");
        var cohort = await store.GetPairwiseCohortAsync(project.Id);
        var slot = cohort.Comparisons.Where(comparison => comparison.Order == claimed.Order).OrderBy(comparison => comparison.AttemptSequence).ToArray();
        AssertEx.Equal(expected: 2, slot.Length);
        AssertEx.Equal(expected: 1, slot[0].AttemptSequence);
        AssertEx.Equal(expected: 2, slot[1].AttemptSequence, "The retry is a new row at the next attempt sequence, not a resurrection of the failed one.");
    }

    [Test]
    public async Task ComparisonSetVersion_MovesOnEveryTerminalization_SoAFitOverARebuiltSetIsStale()
    {
        await using var context = await CreateSchemaAsync("comparison-set-version.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var afterInsert = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;

        var first = await ClaimComparisonAsync(store);
        await store.MarkComparisonSucceededAsync(new BenchmarkComparisonSuccessCommand
        {
            QueueSequence = first.QueueSequence,
            ExpectedWorkVersion = first.Version,
            Verdict = "a",
            ResultJson = null,
            AnswerATruncated = false,
            AnswerBTruncated = false
        });
        var second = await ClaimComparisonAsync(store);
        await store.MarkComparisonCancelledAsync(second.QueueSequence, second.Version);

        var afterTerminalizations = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.Equal(afterInsert + 2, afterTerminalizations, "Inserting and terminalizing are the only two ways the set changes, and both move the counter.");
    }

    [Test]
    public async Task MarkComparisonSucceededAsync_ClaimsTheCohortForItsExecutionKey()
    {
        await using var context = await CreateSchemaAsync("comparison-promotes.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (_, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var claimed = await ClaimComparisonAsync(store);
        _ = await store.MarkComparisonLaunchReadyAsync(claimed.ComparisonId, claimed.QueueSequence, claimed.Version, Receipt(), ExecutionKey);

        await store.MarkComparisonSucceededAsync(new BenchmarkComparisonSuccessCommand
        {
            QueueSequence = claimed.QueueSequence,
            ExpectedWorkVersion = claimed.Version,
            Verdict = "tie",
            ResultJson = null,
            AnswerATruncated = false,
            AnswerBTruncated = false
        });

        // A pairwise cohort has no judge attempts to claim the reference key, so a comparison must do it — or every
        // fit over the cohort refuses as execution-identity-incomplete and nothing is ever rankable.
        var promoted = AssertEx.NotNull(await store.GetJudgePolicyRevisionAsync(revision.Id));
        AssertEx.Equal(ExecutionKey, promoted.ReferenceExecutionKey);
    }

    [Test]
    public async Task PublishPairwiseFitAsync_SwitchesThePointerInOneTransaction_AndRefusesADuplicateKey()
    {
        await using var context = await CreateSchemaAsync("publish-fit.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);

        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:first", setVersion: 1, runs)));
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:second", setVersion: 2, runs)));

        context.ChangeTracker.Clear();
        var stored = await context.BenchmarkPairwiseFits.AsNoTracking().Where(fit => fit.ProjectId == project.Id).ToListAsync();
        AssertEx.Equal(expected: 2, stored.Count, "A fit is immutable: publishing a new one keeps the old row as history.");
        AssertEx.Equal(expected: 1, stored.Count(fit => fit.IsActive), "At most one active fit per scope — the filtered unique index makes two unrepresentable.");
        AssertEx.Equal("v1:second", AssertEx.NotNull(await store.GetActivePairwiseFitAsync(project.Id)).FitKey);

        // A racing second terminalization recomputes the SAME key from the same inputs. It must no-op, not mint a twin.
        AssertEx.False(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:second", setVersion: 2, runs)));
        AssertEx.Equal("v1:second", AssertEx.NotNull(await store.GetActivePairwiseFitAsync(project.Id)).FitKey,
            "The duplicate is swallowed and the standing fit is left exactly as it was.");
    }

    [Test]
    public async Task Ranking_PairwiseMode_ReadsScoresFromTheActiveFit_AndAnOperatorScoreStillWins()
    {
        await using var context = await CreateSchemaAsync("ranking-pairwise.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 3);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var setVersion = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:ranked", setVersion, runs, [69, 50, 31])));

        var ranked = await store.ListAllRunsAsync(project.Id);
        var top = ranked.Items.Single(run => run.Id == runs[0]);
        AssertEx.Equal<int?>(69, top.QualityScore);
        AssertEx.Equal(BenchmarkQualityScoreSources.Pairwise, top.QualityScoreSource);
        AssertEx.Equal<int?>(1, top.Rank);
        AssertEx.Equal<int?>(3, ranked.Items.Single(run => run.Id == runs[2]).Rank, "The dense rank is over the fitted strengths.");
        AssertEx.Null(top.Judge?.RankExclusionReason, "A run the fit scored is ranked, with nothing to explain.");
        await AssertDetailMatchesRankingAsync(store, top);

        // The operator override outranks the fit exactly as it outranks a pointwise judge score.
        var overridden = await store.SetUserScoreAsync(runs[2], 100, ranked.Items.Single(run => run.Id == runs[2]).Version);
        AssertEx.Equal<int?>(100, overridden.QualityScore);
        AssertEx.Equal(BenchmarkQualityScoreSources.User, overridden.QualityScoreSource);
        var afterOverride = await store.ListAllRunsAsync(project.Id);
        AssertEx.Equal<int?>(100, afterOverride.Items.Single(run => run.Id == overridden.Id).QualityScore);
        AssertEx.Equal(BenchmarkQualityScoreSources.User, afterOverride.Items.Single(run => run.Id == overridden.Id).QualityScoreSource);
        await AssertDetailMatchesRankingAsync(store, afterOverride.Items.Single(run => run.Id == overridden.Id));

        var cleared = await store.SetUserScoreAsync(overridden.Id, score: null, overridden.Version);
        AssertEx.Equal<int?>(31, cleared.QualityScore);
        AssertEx.Equal(BenchmarkQualityScoreSources.Pairwise, cleared.QualityScoreSource);
        AssertEx.Null(cleared.Judge?.RankExclusionReason);
        await AssertDetailMatchesRankingAsync(store, ranked.Items.Single(run => run.Id == cleared.Id));
    }

    [Test]
    public async Task Ranking_ActiveFitWasFitOverAnOlderComparisonSet_IsNotRankedAndReadsPairwiseStale()
    {
        await using var context = await CreateSchemaAsync("ranking-stale.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var setVersion = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:stale", setVersion, runs, [70, 30])));

        // One comparison terminalizes, so the set the fit covered is no longer the set on disk.
        var claimed = await ClaimComparisonAsync(store);
        await store.MarkComparisonFailedAsync(claimed.QueueSequence, claimed.Version, "interrupted");

        var ranked = await store.ListAllRunsAsync(project.Id);
        foreach (var run in ranked.Items)
        {
            AssertEx.Null(run.QualityScore, "A fit over a set that has moved must not rank anything.");
            AssertEx.Equal(BenchmarkRunJudgeStates.ReasonPairwiseStale, run.Judge?.RankExclusionReason);
            await AssertDetailMatchesRankingAsync(store, run);
        }
    }

    [Test]
    public async Task Ranking_RunAbsentFromTheActiveFit_ReadsPairwiseInsufficient()
    {
        await using var context = await CreateSchemaAsync("ranking-absent.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 3);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var setVersion = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:partial", setVersion, [runs[0], runs[1]], [60, 40])));

        var ranked = await store.ListAllRunsAsync(project.Id);
        var stranded = ranked.Items.Single(run => run.Id == runs[2]);
        AssertEx.Null(stranded.QualityScore);
        AssertEx.Equal(BenchmarkRunJudgeStates.ReasonPairwiseInsufficient, stranded.Judge?.RankExclusionReason);
        await AssertDetailMatchesRankingAsync(store, stranded);
        AssertEx.Equal<int?>(60, ranked.Items.Single(run => run.Id == runs[0]).QualityScore, "The runs the fit did cover still rank.");
    }

    [Test]
    public async Task Ranking_PairwiseCohortWithNoFitYet_ReadsPairwisePending()
    {
        await using var context = await CreateSchemaAsync("ranking-pending.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);

        var ranked = await store.ListAllRunsAsync(project.Id);
        AssertEx.True(ranked.Items.All(run => run.Judge?.RankExclusionReason == BenchmarkRunJudgeStates.ReasonPairwisePending),
            "Comparisons enqueued and no fit yet is a cohort still judging, and it says so rather than reading as unscored.");
        await AssertDetailMatchesRankingAsync(store, ranked.Items.Single(run => run.Id == runs[0]));
    }

    [Test]
    public async Task Ranking_CurrentFitWithAnUnreadableScoresBlob_RanksAsNoFitAndWarnsWithoutTheBlob()
    {
        // Decision C-b on the store's own read: a corrupt blob on a CURRENT fit must not fail the run list or the cell
        // table (a 500 on every Benchmarks page); it ranks as if no fit were published and says so once per read.
        await using var context = await CreateSchemaAsync("ranking-corrupt.sqlite");
        var logger = new RecordingLogger<BenchmarkStore>();
        var store = new BenchmarkStore(context, TimeProvider.System, logger);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var setVersion = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:corrupt", setVersion, runs, scoresJson: "[{\"runId\": secret-blob")));
        var fit = AssertEx.NotNull(await store.GetActivePairwiseFitAsync(project.Id));

        var ranked = await store.ListAllRunsAsync(project.Id);
        var cells = await store.ListCellsAsync(project.Id);

        foreach (var run in ranked.Items)
        {
            AssertEx.Null(run.QualityScore, "An unreadable fit ranks nothing.");
            AssertEx.Equal(BenchmarkRunJudgeStates.ReasonPairwisePending, run.Judge?.RankExclusionReason);
        }

        AssertEx.True(cells.Cells.All(static cell => cell.Quality is null), "No cell takes a quality from an unreadable fit.");
        AssertEx.True(Warnings(logger).Count >= 2, "Each read warns.");
        AssertEx.True(Warnings(logger).All(message => message.Contains(fit.Id.ToString(), StringComparison.Ordinal)
                                                      && message.Contains(project.Id.ToString(), StringComparison.Ordinal)));
        AssertEx.False(Warnings(logger).Any(static message => message.Contains("secret-blob", StringComparison.Ordinal)),
            "The Warning must not carry blob content.");
    }

    [Test]
    public async Task Ranking_CurrentFitWithANullAndADuplicateEntry_SkipsTheNullKeepsTheFirstAndWarnsOncePerRead()
    {
        // The fitter never writes either, but a blob that does must not fail the run list or the cell table with an
        // ArgumentException from ToDictionary. Same rule as the listing and the exports: skip null, first entry wins.
        await using var context = await CreateSchemaAsync("ranking-duplicate.sqlite");
        var logger = new RecordingLogger<BenchmarkStore>();
        var store = new BenchmarkStore(context, TimeProvider.System, logger);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var setVersion = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:duplicate", setVersion, runs,
            scoresJson: DefectiveScoresJson(runs[0], runs[1]))));
        var fit = AssertEx.NotNull(await store.GetActivePairwiseFitAsync(project.Id));

        var ranked = await store.ListAllRunsAsync(project.Id);
        AssertEx.Equal(expected: 1, Warnings(logger).Count, "One read of a defective blob warns once.");
        var page = await store.ListRunsAsync(project.Id, skip: 0, take: 10);
        var cells = await store.ListCellsAsync(project.Id);

        foreach (var items in new[]
                 {
                     ranked.Items,
                     page.Items
                 })
        {
            AssertEx.Equal<int?>(70, items.Single(run => run.Id == runs[0]).QualityScore, "The first entry for a run named twice wins.");
            AssertEx.Equal<int?>(30, items.Single(run => run.Id == runs[1]).QualityScore);
        }

        AssertEx.True(cells.Cells.Any(static cell => cell.Quality is not null), "The cell table still ranks from the normalized fit.");
        AssertEx.True(Warnings(logger).All(message => message.Contains(fit.Id.ToString(), StringComparison.Ordinal)));
    }

    /// <summary>A blob the fitter cannot write: a null element, then <paramref name="first" /> twice (70, then 10).</summary>
    private static string DefectiveScoresJson(Guid first, Guid second) =>
        "[null,"
        + JsonSerializer.Serialize(new BenchmarkPairwiseScoreEntry(first, 70, 60, 80, 2, 1000, null), ScoreOptions)
        + ","
        + JsonSerializer.Serialize(new BenchmarkPairwiseScoreEntry(first, 10, 5, 15, 2, 1000, null), ScoreOptions)
        + ","
        + JsonSerializer.Serialize(new BenchmarkPairwiseScoreEntry(second, 30, 20, 40, 2, 1000, null), ScoreOptions)
        + "]";

    [Test]
    public async Task Ranking_ProjectThatNeverEnqueuedAComparison_StaysOnThePointwisePath()
    {
        await using var context = await CreateSchemaAsync("ranking-pointwise.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, _, runs) = await SeedCohortAsync(store, runCount: 1, pairwise: false);

        var ranked = await store.ListAllRunsAsync(project.Id);

        // ComparisonSetVersion is still 0, which is how the read knows the project judges pointwise without decrypting
        // a policy blob per page. The reason is therefore the POINTWISE vocabulary — here the seeded attempt's own
        // failure, because this activation resolved no judge runtime — and never a pairwise one.
        var reason = ranked.Items.Single(run => run.Id == runs[0]).Judge?.RankExclusionReason;
        AssertEx.Equal(BenchmarkRunJudgeStates.ReasonJudgeFailed, reason);
        AssertEx.False(reason?.StartsWith("pairwise-", StringComparison.Ordinal) == true, "A pointwise project must never read a pairwise reason.");
    }

    /// <summary>
    ///     One model with repeats: the planner forms no pair, so no comparison is enqueued and the version stays 0, yet the
    ///     fitter publishes a refusal. The read must report that refusal, not fall back to a pointwise ranking.
    /// </summary>
    [Test]
    public async Task Ranking_ComparisonFreeRefusalAtVersionZero_ReadsPairwiseInsufficient()
    {
        await using var context = await CreateSchemaAsync("ranking-comparison-free-refusal.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        AssertEx.Equal(expected: 0, (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion);
        var refusal = JsonSerializer.Serialize(runs.Select(static run => new BenchmarkPairwiseScoreEntry(run, null, null, null, 0, 0,
                BenchmarkRunJudgeStates.ReasonPairwiseInsufficient)),
            ScoreOptions);
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:no-pairs", setVersion: 0, runs, scoresJson: refusal)));

        var ranked = await store.ListAllRunsAsync(project.Id);

        foreach (var run in runs)
        {
            var item = ranked.Items.Single(candidate => candidate.Id == run);
            AssertEx.Null(item.QualityScore);
            AssertEx.Equal(BenchmarkRunJudgeStates.ReasonPairwiseInsufficient, item.Judge?.RankExclusionReason);
            await AssertDetailMatchesRankingAsync(store, item);
        }
    }

    [Test]
    public async Task DeleteRunAsync_WhileAComparisonNamingItIsQueued_IsRefusedFromEitherSideOfThePair()
    {
        await using var context = await CreateSchemaAsync("delete-live-comparison.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        var (runA, runB) = runs[0].CompareTo(runs[1]) < 0 ? (runs[0], runs[1]) : (runs[1], runs[0]);

        // The B side is the one a work-item guard cannot see: a comparison's work item names only the canonical FIRST
        // run, so deleting B would walk straight past "is anything queued for this run".
        var refusedB = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => DeleteAsync(store, runB));
        var refusedA = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => DeleteAsync(store, runA));

        AssertEx.Equal("ActiveRun", refusedB.Code);
        AssertEx.Equal("ActiveRun", refusedA.Code);
        AssertEx.Equal(expected: 2, (await store.GetPairwiseCohortAsync(project.Id)).Comparisons.Count);
    }

    [Test]
    public async Task DeleteRunAsync_OfAFittedParticipant_RemovesItsComparisonsAndRetiresTheFit()
    {
        await using var context = await CreateSchemaAsync("delete-fitted-participant.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 3);
        _ = await store.EnsureComparisonsAsync(revision, Slots(runs), Runtime(), null);
        for (var index = 0; index < 6; index++)
        {
            var claimed = await ClaimComparisonAsync(store);
            await store.MarkComparisonSucceededAsync(new BenchmarkComparisonSuccessCommand
            {
                QueueSequence = claimed.QueueSequence,
                ExpectedWorkVersion = claimed.Version,
                Verdict = "a",
                ResultJson = null,
                AnswerATruncated = false,
                AnswerBTruncated = false
            });
        }

        var beforeVersion = (await store.GetPairwiseCohortAsync(project.Id)).ComparisonSetVersion;
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:fitted", beforeVersion, runs, [70, 50, 30])));

        await DeleteAsync(store, runs[2]);

        var cohort = await store.GetPairwiseCohortAsync(project.Id);
        AssertEx.Equal(expected: 2, cohort.Candidates.Count);
        AssertEx.Equal(expected: 2, cohort.Comparisons.Count, "Only the surviving pair's two orders are left; four comparisons named the deleted run.");
        AssertEx.True(cohort.Comparisons.All(comparison => comparison.RunAId != runs[2] && comparison.RunBId != runs[2]),
            "A comparison's run ids declare no foreign key, so one naming a deleted run would simply sit there forever.");
        AssertEx.True(cohort.ComparisonSetVersion > beforeVersion, "The set the fit covered has changed, and staleness is that one integer.");

        // The published fit ranked a run that no longer exists, so it is retired rather than left stale-but-active:
        // the next planner pass re-fits the cohort that is actually left.
        AssertEx.Null(await store.GetActivePairwiseFitAsync(project.Id));
        context.ChangeTracker.Clear();
        AssertEx.Empty(await context.BenchmarkWorkItems.AsNoTracking()
                                    .Where(item => item.Kind == BenchmarkWorkKind.Comparison && item.RunId == runs[2])
                                    .ToListAsync());

        // Re-plannable: the surviving pair is already covered both ways round, so a planner pass adds nothing new.
        AssertEx.Equal(expected: 0, await store.EnsureComparisonsAsync(revision, Slots([runs[0], runs[1]]), Runtime(), null));
    }

    [Test]
    public async Task GetPairwiseCohortAsync_CarriesEachRunsTaskItemAndCell()
    {
        // A candidate with a null case and an empty hash puts a suite's runs in one group, paired across items.
        // The cohort must carry what each run was asked and which model answered.
        await using var context = await CreateSchemaAsync("cohort-task-identity.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, _, runs) = await SeedCohortAsync(store, runCount: 2);
        var item = Guid.NewGuid();
        string[] cells = ["cell-27b", "cell-9b"];
        for (var index = 0; index < runs.Length; index++)
        {
            var runId = runs[index];
            var entity = await context.BenchmarkRuns.SingleAsync(run => run.Id == runId);
            entity.TaskItemId = item;
            entity.TaskInputHash = "v1:item-hash";
            entity.PrimaryModelName = cells[index];
        }

        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var candidates = (await store.GetPairwiseCohortAsync(project.Id)).Candidates;

        AssertEx.True(candidates.All(candidate => candidate.TaskCaseId == item && candidate.TaskInputHash == "v1:item-hash"),
            "Each candidate names the task item it answered.");
        AssertEx.Equal("cell-27b, cell-9b", string.Join(", ", candidates.Select(static candidate => candidate.ModelName)));
    }

    [Test]
    public async Task DeleteRunAsync_OnAPointwiseProject_TouchesNoPairwiseState()
    {
        await using var context = await CreateSchemaAsync("delete-pointwise.sqlite");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var (project, revision, runs) = await SeedCohortAsync(store, runCount: 2, pairwise: false);
        AssertEx.True(await store.PublishPairwiseFitAsync(Fit(project, revision, "v1:untouched", setVersion: 1, runs)));

        await DeleteAsync(store, runs[1]);

        // No comparison ever named this run, so nothing pairwise is invalidated by its removal.
        AssertEx.Equal("v1:untouched", AssertEx.NotNull(await store.GetActivePairwiseFitAsync(project.Id)).FitKey);
    }

    private static async Task DeleteAsync(BenchmarkStore store, Guid runId) =>
        await store.DeleteRunAsync(runId, AssertEx.NotNull(await store.GetRunAsync(runId)).Version);

    /// <summary>
    ///     A fitted score lives in the fit row and nowhere else. Per-run copies were the design that let a crash
    ///     between run four and run five leave a ranking blended from two fits, every row internally consistent and the
    ///     order wrong — so the columns must not come back by accident.
    /// </summary>
    [Test]
    public void BenchmarkRun_HasNoPairwiseColumns()
    {
        var offenders = typeof(BenchmarkRun).GetProperties()
                                            .Where(static property => property.Name.Contains("Pairwise", StringComparison.OrdinalIgnoreCase))
                                            .Select(static property => property.Name)
                                            .ToArray();

        AssertEx.Empty(offenders, $"BenchmarkRun must carry no pairwise columns, found: {string.Join(", ", offenders)}");
    }

    private async Task<NodeChatDbContext> CreateSchemaAsync(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        var context = AgentDefinitionTestContextFactory.Create(Path.Combine(_rootPath, fileName), _keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    /// <summary>A judged project whose runs all succeeded with stored output — the eligible set a cohort pairs.</summary>
    private static async Task<(BenchmarkProjectRecord Project, BenchmarkJudgePolicyRevisionRecord Revision, Guid[] Runs)> SeedCohortAsync(BenchmarkStore store,
        int runCount,
        bool pairwise = true)
    {
        var created = await store.CreateProjectAsync(CreateProject());
        var activation = await store.ActivateJudgePolicyAsync(created.Id, created.Version, PolicyBytes, PolicyHash);
        var project = AssertEx.NotNull(await store.GetProjectAsync(created.Id));
        List<Guid> runs = [];
        for (var index = 0; index < runCount; index++)
        {
            var current = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            var run = await store.StartRunAsync(CreateRun(current));
            var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
            _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
            {
                RunId = run.Id,
                ExpectedWorkVersion = claimed.Run.Version,
                OutputPartsJson = Encoding.UTF8.GetBytes("[{\"kind\":\"output\",\"content\":\"answer\"}]"),
                LastStreamSequence = index + 1,
                EffectiveContextTokens = 4096,
                DurationMs = 100,
                TotalTokens = 12,
                TokensPerSecond = 120,
                JudgeAttempt = new BenchmarkJudgeAttemptSeed
                {
                    ExpectedJudgePolicyRevisionId = activation.Revision.Id,
                    SeedPointwiseAttempts = !pairwise
                }
            });
            runs.Add(run.Id);
        }

        // The candidate order the planner pairs in is (CreatedAtUtc, Id); the assertions above name runs by that order.
        var cohort = await store.GetPairwiseCohortAsync(project.Id);
        return (AssertEx.NotNull(await store.GetProjectAsync(project.Id)),
            activation.Revision,
            [.. cohort.Candidates.Select(static candidate => candidate.RunId)]);
    }

    private static async Task AssertDetailMatchesRankingAsync(BenchmarkStore store, BenchmarkRunRecord summary)
    {
        var detail = AssertEx.NotNull(await store.GetRunAsync(summary.Id));
        AssertEx.Equal(summary.QualityScore, detail.QualityScore);
        AssertEx.Equal(summary.QualityScoreSource, detail.QualityScoreSource);
        AssertEx.Equal(summary.Judge?.RankExclusionReason, detail.Judge?.RankExclusionReason);
        AssertEx.Equal(summary.Judge?.AttemptId, detail.Judge?.AttemptId);
        AssertEx.Null(detail.Rank);
    }

    private static BenchmarkPairwiseSlot[] Slots(IReadOnlyList<Guid> runs)
    {
        List<BenchmarkPairwiseSlot> slots = [];
        for (var first = 0; first < runs.Count; first++)
        {
            for (var second = first + 1; second < runs.Count; second++)
            {
                var (runA, runB) = runs[first].CompareTo(runs[second]) < 0 ? (runs[first], runs[second]) : (runs[second], runs[first]);
                slots.Add(new BenchmarkPairwiseSlot
                {
                    RunAId = runA,
                    RunBId = runB,
                    TaskCaseId = null,
                    TaskInputHash = string.Empty
                });
            }
        }

        return [.. slots];
    }

    private static async Task<(long QueueSequence, long Version, Guid ComparisonId, int Order)> ClaimComparisonAsync(BenchmarkStore store)
    {
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(BenchmarkWorkKind.Comparison, claimed.Kind);
        var comparisonId = claimed.ComparisonId ?? throw new InvalidOperationException("A claimed comparison must name its comparison.");
        var comparison = AssertEx.NotNull(await store.GetComparisonAsync(comparisonId));
        return (claimed.QueueSequence, claimed.Version, comparison.Id, comparison.Order);
    }

    private static BenchmarkPairwiseFitCommand Fit(BenchmarkProjectRecord project,
        BenchmarkJudgePolicyRevisionRecord revision,
        string fitKey,
        int setVersion,
        IReadOnlyList<Guid> runs,
        IReadOnlyList<int>? scores = null,
        string? scoresJson = null) =>
        new()
        {
            ProjectId = project.Id,
            PolicyRevisionId = revision.Id,
            CohortGeneration = revision.CohortGeneration,
            TaskCaseId = null,
            FitKey = fitKey,
            JudgeExecutionKey = string.Empty,
            ComparisonSetVersion = setVersion,
            FittedSetJson = "[]",
            ScoresJson = scoresJson ?? JsonSerializer.Serialize(runs.Select((run, index) => new BenchmarkPairwiseScoreEntry(run,
                    scores is null ? 50 : scores[index],
                    null,
                    null,
                    2,
                    1000,
                    null)),
                ScoreOptions),
            Iterations = 12,
            BootstrapReplicates = 1000
        };

    private static ReadOnlyMemory<byte> Runtime() =>
        Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");

    private static BenchmarkLaunchReceiptCommand Receipt() =>
        new()
        {
            ReceiptJson = "{\"receipt\":true}",
            EnvironmentFactsJson = "{\"facts\":true}",
            EnvironmentFactsHash = "facts-hash",
            ReceiptHash = "receipt-hash",
            EffectiveLaunchIdentity = "identity",
            EffectiveBackend = "cuda",
            PlacementOffloaded = 32,
            PlacementTotal = 32,
            ExecutableSha256 = "sha",
            HasAuxAssets = true,
            KvCacheTypeSource = "auto"
        };

    private static BenchmarkProjectInput CreateProject() =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "Benchmark",
            CoreTaskJson = Encoding.UTF8.GetBytes("{\"task\":\"answer\"}"),
            ContextTokens = 4096,
            AgentDefinitionId = Guid.NewGuid()
        };

    private static BenchmarkStartRunCommand CreateRun(BenchmarkProjectRecord project) =>
        new()
        {
            RunId = Guid.NewGuid(),
            ProjectId = project.Id,
            ExpectedProjectVersion = project.Version,
            RuntimeSnapshotJson = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}"),
            PrimaryModelName = "model.gguf",
            PrimaryModelOrigin = LocalModelOrigin.Imported,
            ModelContentFingerprint = "v1:" + new string('a', 64),
            AgentName = "Agent",
            AgentVersion = 1,
            RequestedContextTokens = 4096
        };

    private static List<string> Warnings(RecordingLogger<BenchmarkStore> logger) =>
        [.. logger.Entries.Where(static entry => entry.Level == LogLevel.Warning).Select(static entry => entry.Message)];
}
