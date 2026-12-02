namespace XE_Local_AI_Engine.Client.Persistence.Tests.Benchmarks;

using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;

[Category(TestCategories.Integration)]
public sealed class BenchmarkStoreTests : IDisposable
{
    private const string PolicyHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly byte[] PolicyBytes = Encoding.UTF8.GetBytes("{\"rubric\":\"v1\"}");
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly INodeSqliteKeyHolder _keyHolder = new NullNodeSqliteKeyHolder();

    public void Dispose()
    {
        _keyHolder.Dispose();
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task ProjectAndRunLifecycle_UsesFreezeCasScoreAndExplicitDelete()
    {
        var databasePath = GetDatabasePath("lifecycle.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));

        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => store.UpdateProjectAsync(project.Id, project.Version, CreateProject(project.Id)));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(run.Id, claimed.RunId);
        AssertEx.Equal(BenchmarkWorkKind.Primary, claimed.Kind);
        var succeeded = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 120
        });
        var scored = await store.SetUserScoreAsync(run.Id, 5, succeeded.Version);
        AssertEx.Equal(expected: 5, scored.UserScore);

        await store.DeleteRunAsync(run.Id, scored.Version);
        var editable = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        AssertEx.False(editable.IsFrozen, "Deleting the last terminal run should derive an editable project.");
        var updated = await store.UpdateProjectAsync(project.Id, editable.Version, CreateProject(project.Id) with
        {
            Name = "Updated"
        });
        AssertEx.Equal("Updated", updated.Name);
    }

    [Test]
    public async Task ProjectFidelitySettings_SurviveACreateAnUpdateAndAReadBack_AndFreezeWithTheRestOfTheProject()
    {
        // These five fidelity fields must round-trip through both project write paths. They share the write with
        // Name and ContextTokens, so they also inherit the freeze: a project with runs refuses the whole edit.
        var databasePath = GetDatabasePath("project-fidelity.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);

        var created = await store.CreateProjectAsync(CreateProject() with
        {
            FidelityEnabled = true,
            FidelityKldEnabled = true,
            FidelityChunks = 50,
            FidelityKldBaseModelName = "base.gguf",
            FidelityKldBaseFingerprint = "v1:" + new string('b', 64)
        });

        var readBack = AssertEx.NotNull(await store.GetProjectAsync(created.Id));
        AssertEx.True(readBack.FidelityEnabled);
        AssertEx.True(readBack.FidelityKldEnabled);
        AssertEx.Equal<int?>(50, readBack.FidelityChunks);
        AssertEx.Equal("base.gguf", readBack.FidelityKldBaseModelName);
        AssertEx.Equal("v1:" + new string('b', 64), readBack.FidelityKldBaseFingerprint);

        // Changing the base resets what a stored KLD figure is comparable against; the store's job is only to record
        // the new selection faithfully, and the display gate does the rest from the digest.
        var updated = await store.UpdateProjectAsync(created.Id, readBack.Version, CreateProject(created.Id) with
        {
            FidelityEnabled = true,
            FidelityChunks = 200,
            FidelityKldBaseModelName = "other-base.gguf",
            FidelityKldBaseFingerprint = "v1:" + new string('c', 64)
        });
        AssertEx.False(updated.FidelityKldEnabled, "An omitted flag turns it off, exactly as every other project field behaves.");
        AssertEx.Equal<int?>(200, updated.FidelityChunks);
        AssertEx.Equal("other-base.gguf", updated.FidelityKldBaseModelName);

        _ = await store.StartRunAsync(CreateRun(updated));
        var frozen = AssertEx.NotNull(await store.GetProjectAsync(created.Id));
        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => store.UpdateProjectAsync(created.Id, frozen.Version, CreateProject(created.Id) with
        {
            FidelityEnabled = false
        }));
        AssertEx.True(AssertEx.NotNull(await store.GetProjectAsync(created.Id)).FidelityEnabled, "The refused edit changed nothing.");
    }

    [Test]
    public async Task UpdateProjectFidelity_WritesThroughTheFreezeAndLeavesStoredMeasurementsAlone()
    {
        // The ordinary project write refuses a frozen project because its runs were measured against the task,
        // context and agent it carries. The fidelity settings are none of those: they decide what gets measured NEXT.
        // Changing the base model therefore does not touch a stored number — it changes the digest the project now
        // expects, which is what makes the old figure read stale instead of silently comparable.
        var databasePath = GetDatabasePath("project-fidelity-patch.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        const string OldDigest = "v1:" + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var project = await store.CreateProjectAsync(CreateProject() with
        {
            FidelityEnabled = true,
            FidelityKldEnabled = true,
            FidelityKldBaseModelName = "base.gguf",
            FidelityKldBaseFingerprint = "v1:" + new string('b', 64)
        });
        var run = await store.StartRunAsync(CreateRun(project));
        var primary = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = primary.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 120
        });

        // Freeze queued the fidelity item beside the run; terminalize it so the run carries a stored KLD figure.
        var fidelity = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkFidelitySucceededAsync(new BenchmarkFidelitySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = fidelity.Version,
            FidelityAttemptId = fidelity.FidelityAttemptId!.Value,
            PerplexityMean = 6.5,
            KldMean = 0.01,
            BaseModelName = "base.gguf",
            BaseModelContentFingerprint = "v1:" + new string('b', 64),
            BaseLogitsDigest = OldDigest
        });

        var frozen = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        AssertEx.True(frozen.IsFrozen, "The project has a run, so every ordinary edit is refused.");
        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() =>
            store.UpdateProjectAsync(project.Id, frozen.Version, CreateProject(project.Id)));

        var change = await store.UpdateProjectFidelityAsync(project.Id, frozen.Version,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = true,
                FidelityKldEnabled = true,
                FidelityChunks = 50,
                FidelityKldBaseModelName = "other-base.gguf",
                FidelityKldBaseFingerprint = "v1:" + new string('c', 64)
            });

        AssertEx.Equal("other-base.gguf", change.Project.FidelityKldBaseModelName);
        AssertEx.Equal<int?>(50, change.Project.FidelityChunks);
        AssertEx.True(change.Project.IsFrozen, "The write went through the freeze; it did not lift it.");
        AssertEx.Empty(change.EnqueuedRunIds, "Nothing was re-measured — the operator did not ask for that.");

        // The measurement is untouched and still carries the digest it was measured under, so the display gate has
        // both halves it needs to decide the figure is stale rather than deleting or rewriting it.
        var measured = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        AssertEx.Equal(OldDigest, measured.Fidelity?.KldBaseLogitsDigest);
        AssertEx.Equal(1, (await store.ListFidelityAttemptsAsync(run.Id)).Count);
    }

    [Test]
    public async Task UpdateProjectFidelity_WithMeasureExisting_QueuesOneItemPerUnmeasuredSucceededCell()
    {
        var databasePath = GetDatabasePath("project-fidelity-measure-existing.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());

        // Two succeeded runs and one still queued. Fidelity was off, so none of them has an attempt.
        var succeeded = new List<Guid>();
        for (var index = 0; index < 2; index++)
        {
            var current = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            var run = await store.StartRunAsync(CreateRun(current));
            var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
            _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
            {
                RunId = run.Id,
                ExpectedWorkVersion = claimed.Run.Version,
                OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
                LastStreamSequence = 7,
                EffectiveContextTokens = 4096,
                DurationMs = 100,
                TotalTokens = 12,
                TokensPerSecond = 120
            });
            succeeded.Add(run.Id);
        }

        var withQueued = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var queuedRun = await store.StartRunAsync(CreateRun(withQueued));

        var latest = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var change = await store.UpdateProjectFidelityAsync(latest.Id, latest.Version,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = true,
                FidelityKldEnabled = false,
                FidelityChunks = null,
                FidelityKldBaseModelName = null,
                FidelityKldBaseFingerprint = null
            },
            measureExisting: true);

        AssertEx.Equal(2, change.EnqueuedRunIds.Count, "Only the succeeded cells; the queued run gets its item at its own terminalization.");
        AssertEx.True(change.EnqueuedRunIds.OrderBy(static id => id).SequenceEqual(succeeded.OrderBy(static id => id)));
        AssertEx.Equal(1, (await store.ListFidelityAttemptsAsync(succeeded[0])).Count);
        AssertEx.Empty(await store.ListFidelityAttemptsAsync(queuedRun.Id));

        // Idempotent: a second measureExisting write finds nothing left to measure rather than doubling the queue.
        var after = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var again = await store.UpdateProjectFidelityAsync(after.Id, after.Version,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = true,
                FidelityKldEnabled = false,
                FidelityChunks = null,
                FidelityKldBaseModelName = null,
                FidelityKldBaseFingerprint = null
            },
            measureExisting: true);

        AssertEx.Empty(again.EnqueuedRunIds);
        AssertEx.Equal(1, (await store.ListFidelityAttemptsAsync(succeeded[0])).Count);
    }

    [Test]
    public async Task ListMissingFidelityModelNames_NamesOnlyTheModelsAMeasureExistingWriteWouldEnqueue()
    {
        // The KLD base check runs on these names: a model whose runs are already measured must not block measuring the rest.
        var databasePath = GetDatabasePath("project-fidelity-candidate-models.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var measured = await SucceedRunAsync("measured.gguf", fingerprint: 'c');
        _ = await SucceedRunAsync("model.gguf", fingerprint: 'a');
        _ = await store.EnqueueFidelityAsync(measured, "ppl");

        var names = await store.ListMissingFidelityModelNamesAsync(project.Id);

        AssertEx.Equal("model.gguf", string.Join(", ", names));

        async Task<Guid> SucceedRunAsync(string model, char fingerprint)
        {
            var current = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            var run = await store.StartRunAsync(CreateRun(current) with
            {
                PrimaryModelName = model,
                ModelContentFingerprint = "v1:" + new string(fingerprint, 64)
            });
            var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
            _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
            {
                RunId = run.Id,
                ExpectedWorkVersion = claimed.Run.Version,
                OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
                LastStreamSequence = 7,
                EffectiveContextTokens = 4096,
                DurationMs = 100,
                TotalTokens = 12,
                TokensPerSecond = 120
            });
            return run.Id;
        }
    }

    [Test]
    public async Task UpdateProjectFidelity_WithMeasureExisting_LeavesEveryQueuedCellReadingQueued()
    {
        var databasePath = GetDatabasePath("project-fidelity-queued-projection.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 120
        });

        var latest = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        _ = await store.UpdateProjectFidelityAsync(latest.Id, latest.Version,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = true,
                FidelityKldEnabled = false,
                FidelityChunks = null,
                FidelityKldBaseModelName = null,
                FidelityKldBaseFingerprint = null
            },
            measureExisting: true);

        // 'queued' and null are different facts — "a measurement is on its way" versus "fidelity was never asked for" —
        // and the UI renders a different thing for each. The enqueue set the first; nothing may then write the second.
        var measured = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        AssertEx.Equal("queued", AssertEx.NotNull(measured.Fidelity).Status);
    }

    [Test]
    public async Task UpdateProjectFidelity_OnAStaleVersion_Conflicts()
    {
        var databasePath = GetDatabasePath("project-fidelity-cas.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());

        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => store.UpdateProjectFidelityAsync(project.Id, project.Version + 1,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = true,
                FidelityKldEnabled = false,
                FidelityChunks = null,
                FidelityKldBaseModelName = null,
                FidelityKldBaseFingerprint = null
            }));
    }

    [Test]
    public async Task MarkPrimarySucceeded_RoundTripsTheThroughputSplitAndClearsItOnCancellation()
    {
        // Two halves of one invariant. Written: the six columns survive a read back, so the pp/tg split the runtime
        // measured is what the API later serves. Cleared: a run that cancels mid-flight must not keep a throughput
        // reading from a generation that never completed — the same reset the blended columns already get.
        var databasePath = GetDatabasePath("throughput.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        var throughput = new BenchmarkRunThroughput
        {
            TtftMs = 180.25,
            PromptTokens = 123,
            PromptMs = 456.5,
            GenerationTokens = 89,
            GenerationMs = 1011.5,
            CachedPromptTokens = 7,
            SegmentCount = 2
        };

        var succeeded = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 88,
            Throughput = throughput
        });

        var persisted = AssertEx.NotNull(succeeded.Throughput);
        AssertEx.Equal<double?>(180.25, persisted.TtftMs);
        AssertEx.Equal<int?>(123, persisted.PromptTokens);
        AssertEx.Equal<double?>(456.5, persisted.PromptMs);
        AssertEx.Equal<int?>(89, persisted.GenerationTokens);
        AssertEx.Equal<double?>(1011.5, persisted.GenerationMs);
        AssertEx.Equal<int?>(7, persisted.CachedPromptTokens);
        AssertEx.Equal<int?>(2, persisted.SegmentCount);
        AssertEx.Equal<double?>(89 * 1000d / 1011.5, persisted.GenerationTokensPerSecond);
        AssertEx.Equal<double?>(123 * 1000d / 456.5, persisted.PromptTokensPerSecond);

        // A run that never reported timings carries no split at all, rather than a row of zeros.
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var second = await store.StartRunAsync(CreateRun(project));
        var secondClaim = AssertEx.NotNull(await store.ClaimNextAsync());
        var untimed = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = second.Id,
            ExpectedWorkVersion = secondClaim.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 120
        });
        AssertEx.Null(untimed.Throughput, "An unmeasured run must stay unmeasured, never be given an invented split.");
    }

    [Test]
    public async Task ListRuns_ProjectsTheThroughputSplitAndTheRepeatGroup()
    {
        // The LIST is what the runs table, the CSV export and the client-side repeat statistics all read. Its column
        // projection deliberately skips the encrypted payloads — but skipping the throughput columns too left every
        // row's pp/TTFT empty in exactly the three places that display them, while a single-run read showed them fine.
        var databasePath = GetDatabasePath("list-projection.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var groupId = Guid.NewGuid();
        var run = await store.StartRunAsync(CreateRun(project) with
        {
            RepeatGroupId = groupId,
            RepeatIndex = 2,
            IsWarmup = false
        });
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 88,
            Throughput = new BenchmarkRunThroughput
            {
                TtftMs = 180.25,
                PromptTokens = 123,
                PromptMs = 456.5,
                GenerationTokens = 89,
                GenerationMs = 1011.5,
                CachedPromptTokens = 7,
                SegmentCount = 3
            }
        });

        var listed = (await store.ListRunsAsync(project.Id, skip: 0, take: 10)).Items.Single(item => item.Id == run.Id);

        var throughput = AssertEx.NotNull(listed.Throughput);
        AssertEx.Equal<double?>(180.25, throughput.TtftMs);
        AssertEx.Equal<int?>(123, throughput.PromptTokens);
        AssertEx.Equal<int?>(89, throughput.GenerationTokens);
        AssertEx.Equal<int?>(7, throughput.CachedPromptTokens);

        // The column the CSV export and the run detail read to explain a summed prompt figure. The projection is
        // written member by member, so an omitted one empties that column everywhere the LIST feeds while a single-run
        // read keeps showing it — which is why this assertion belongs on the real-database path and not on an endpoint
        // test that mocks the store.
        AssertEx.Equal<int?>(3, throughput.SegmentCount);
        AssertEx.Equal<Guid?>(groupId, listed.RepeatGroupId);
        AssertEx.Equal<int?>(2, listed.RepeatIndex);
        AssertEx.False(listed.IsWarmup);
    }

    [Test]
    public async Task ListRuns_ProjectsTheSameFidelityAsTheSingleRunRead()
    {
        // The list projection hardcoded Fidelity = null, so the PPL/KLD column and the CSV export read "no measurement"
        // for every run while the run detail showed the numbers. Every fidelity state goes through both reads here.
        var databasePath = GetDatabasePath("list-fidelity.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        string?[] states = [null, "queued", "running", "failed", "succeeded"];
        var runIds = new List<Guid>();
        foreach (var state in states)
        {
            project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            var run = await store.StartRunAsync(CreateRun(project));
            runIds.Add(run.Id);
            var entity = await context.BenchmarkRuns.SingleAsync(row => row.Id == run.Id);
            entity.FidelityStatus = state;
            if (state is "failed")
            {
                entity.FidelityAttemptId = Guid.NewGuid();
                entity.FidelityErrorMessage = "llama-perplexity exited 1";
            }
            else if (state is "succeeded")
            {
                entity.FidelityAttemptId = Guid.NewGuid();
                entity.PerplexityMean = 6.7977;
                entity.PerplexityStdErr = 0.074;
                entity.PerplexityChunks = 200;
                entity.PerplexityContextTokens = 512;
                entity.PerplexityCorpusId = "wikitext2";
                entity.KldMean = 0.012;
                entity.KldP99 = 0.31;
                entity.TopTokenAgreement = 0.94;
                entity.KldBaseFingerprint = "v1:" + new string('b', 64);
                entity.KldBaseLogitsDigest = "v1:" + new string('c', 64);
            }
        }

        _ = await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var page = await store.ListRunsAsync(project.Id, skip: 0, take: 10);
        var all = await store.ListAllRunsAsync(project.Id);

        foreach (var runId in runIds)
        {
            var detail = AssertEx.NotNull(await store.GetRunAsync(runId)).Fidelity;
            AssertEx.Equal(detail, page.Items.Single(item => item.Id == runId).Fidelity, "The page must project the detail's fidelity.");
            AssertEx.Equal(detail, all.Items.Single(item => item.Id == runId).Fidelity, "The export read must project the detail's fidelity.");
        }

        AssertEx.Null(page.Items.Single(item => item.Id == runIds[0]).Fidelity, "Never measured is no block, not a block of nulls.");
        var measured = AssertEx.NotNull(page.Items.Single(item => item.Id == runIds[4]).Fidelity);
        AssertEx.Equal<double?>(6.7977, measured.PerplexityMean);
        AssertEx.Equal<double?>(0.94, measured.TopTokenAgreement);
        AssertEx.Equal("v1:" + new string('c', 64), measured.KldBaseLogitsDigest);
        AssertEx.Equal("llama-perplexity exited 1", AssertEx.NotNull(page.Items.Single(item => item.Id == runIds[3]).Fidelity).ErrorMessage);
    }

    [Test]
    public async Task RunSetRevision_MovesOnEveryRunInsertAndDelete_AndNeverOnAStatusOrScoreUpdate()
    {
        var databasePath = GetDatabasePath("run-set-revision.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        async Task<long> RevisionAsync()
        {
            var page = await store.ListRunsAsync(project.Id, skip: 0, take: 1);
            AssertEx.Equal(page.RunSetRevision, (await store.ListAllRunsAsync(project.Id)).RunSetRevision, "the export read and the page read agree");
            return page.RunSetRevision;
        }

        var empty = await RevisionAsync();
        var single = await store.StartRunAsync(CreateRun(project));
        var afterSingle = await RevisionAsync();
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var group = await store.StartRunsAsync([CreateRun(project), CreateRun(project)], project.Version);
        var afterGroup = await RevisionAsync();

        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(single.Id, claimed.RunId);
        var succeeded = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = single.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
            LastStreamSequence = 7,
            EffectiveContextTokens = 4096,
            DurationMs = 100,
            TotalTokens = 12,
            TokensPerSecond = 120
        });
        var scored = await store.SetUserScoreAsync(single.Id, 5, succeeded.Version);
        var cancelled = await store.CancelAsync(group[0].Id, group[0].Version);
        var afterUpdates = await RevisionAsync();

        await store.DeleteRunAsync(single.Id, scored.Version);
        var afterDelete = await RevisionAsync();
        await store.DeleteRunAsync(cancelled.Id, cancelled.Version);
        var afterSecondDelete = await RevisionAsync();

        AssertEx.True(empty < afterSingle, "a single start inserts a run");
        AssertEx.True(afterSingle < afterGroup, "a group start (batch, repeats) inserts runs");
        AssertEx.Equal(afterGroup, afterUpdates, "a claim, a success, a score and a cancel change no membership");
        AssertEx.True(afterUpdates < afterDelete, "a delete removes a run");
        AssertEx.True(afterDelete < afterSecondDelete, "every delete moves it, not only the first");
    }

    [Test]
    public async Task ListRuns_ReadsTheRevisionTheCountAndTheRowsInOneSnapshot()
    {
        // A run deleted between the count and the rows read came back as a total its rows did not hold, under a revision
        // that predated the delete; inside one snapshot all three describe the same run set.
        var databasePath = GetDatabasePath("run-page-snapshot.sqlite");
        var deleteBeforeRows = new RunBeforeTheRowsRead();
        await using var context = AgentDefinitionTestContextFactory.Create(databasePath, _keyHolder, deleteBeforeRows);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        _ = await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var kept = await store.StartRunAsync(CreateRun(project));
        _ = await store.CancelAsync(kept.Id, kept.Version);
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var victim = await store.StartRunAsync(CreateRun(project));
        victim = await store.CancelAsync(victim.Id, victim.Version);
        var before = await store.ListRunsAsync(project.Id, skip: 0, take: 10);
        await using var writerContext = CreateContext(databasePath);
        var writer = new BenchmarkStore(writerContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        deleteBeforeRows.Action = () => writer.DeleteRunAsync(victim.Id, victim.Version);

        var page = await store.ListRunsAsync(project.Id, skip: 0, take: 10);

        AssertEx.Null(deleteBeforeRows.Action, "the delete committed between the count and the rows read");
        AssertEx.Equal(expected: 2, page.TotalCount);
        AssertEx.Equal(page.TotalCount, page.Items.Count, "the rows are the ones the count counted");
        AssertEx.Equal(before.RunSetRevision, page.RunSetRevision, "the revision is the one the rows were read under");
        var after = await store.ListRunsAsync(project.Id, skip: 0, take: 10);
        AssertEx.Equal(expected: 1, after.Items.Count);
        AssertEx.True(after.RunSetRevision > page.RunSetRevision, "the next read sees the delete and its revision");
    }

    [Test]
    public async Task RunSetRevision_AnInsertAfterADeleteInAnotherScope_MovesPastTheDeletesRevision()
    {
        // The inserting scope still tracks the project from its earlier starts; a delete in another scope moves the revision but not the project Version,
        // so an insert that bumped the tracked value wrote back a revision the delete had already committed.
        var databasePath = GetDatabasePath("run-set-revision-two-scopes.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var victim = await store.StartRunAsync(CreateRun(project));
        victim = await store.CancelAsync(victim.Id, victim.Version);
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        _ = await store.StartRunAsync(CreateRun(project));
        await using var otherContext = CreateContext(databasePath);
        var other = new BenchmarkStore(otherContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        await other.DeleteRunAsync(victim.Id, victim.Version);
        var afterDelete = (await other.ListAllRunsAsync(project.Id)).RunSetRevision;

        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        _ = await store.StartRunAsync(CreateRun(project));

        var afterInsert = (await other.ListAllRunsAsync(project.Id)).RunSetRevision;
        AssertEx.True(afterInsert > afterDelete, $"the insert must move past the delete's revision {afterDelete}, got {afterInsert}");
    }

    [Test]
    public async Task ListRuns_LeavesTheConnectionAsItFoundIt()
    {
        var databasePath = GetDatabasePath("run-page-connection.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        _ = await store.StartRunAsync(CreateRun(project));
        var connection = context.Database.GetDbConnection();
        AssertEx.Equal(System.Data.ConnectionState.Closed, connection.State, "precondition: no scope holds the connection");

        _ = await store.ListRunsAsync(project.Id, skip: 0, take: 10);
        AssertEx.Equal(System.Data.ConnectionState.Closed, connection.State, "a page read returns the connection it opened");

        await context.Database.OpenConnectionAsync();
        _ = await store.ListAllRunsAsync(project.Id);
        AssertEx.Equal(System.Data.ConnectionState.Open, connection.State, "a page read leaves a caller's open connection open");
        await context.Database.CloseConnectionAsync();
        AssertEx.Equal(System.Data.ConnectionState.Closed, connection.State, "the caller's one close releases it: the page read took no open it did not give back");
    }

    [Test]
    public async Task ListRuns_ReleasesItsOpen_WhenTheReadTransactionCannotBegin()
    {
        var databasePath = GetDatabasePath("run-page-begin-failure.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var connection = context.Database.GetDbConnection();

        await using (await context.Database.BeginTransactionAsync())
        {
            // SQLite has no nested transactions, so the page's own BEGIN throws on a connection that already holds one.
            _ = await AssertEx.ThrowsAsync<InvalidOperationException>(() => store.ListRunsAsync(project.Id, skip: 0, take: 10));
        }

        AssertEx.Equal(System.Data.ConnectionState.Closed, connection.State, "the failed page read released its open, so the caller's transaction was the last holder");
    }

    [Test]
    public async Task ClaimNext_ConcurrentConsumers_ClaimsLowestSequenceOnce()
    {
        var databasePath = GetDatabasePath("fifo.sqlite");
        await using (var setup = CreateContext(databasePath))
        {
            await setup.Database.EnsureDeletedAsync();
            await setup.Database.EnsureCreatedAsync();
            var store = new BenchmarkStore(setup, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
            var project = await store.CreateProjectAsync(CreateProject());
            _ = await store.StartRunAsync(CreateRun(project));
            project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            _ = await store.StartRunAsync(CreateRun(project));
        }

        await using var firstContext = CreateContext(databasePath);
        await using var secondContext = CreateContext(databasePath);
        var claims = await Task.WhenAll(new BenchmarkStore(firstContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance).ClaimNextAsync(),
            new BenchmarkStore(secondContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance).ClaimNextAsync());
        AssertEx.Equal(expected: 2, claims.Count(static claim => claim is not null));
        AssertEx.Equal(expected: 2, claims.Select(static claim => claim!.QueueSequence).Distinct().Count());
        AssertEx.True(claims[0]!.QueueSequence < claims[1]!.QueueSequence || claims[1]!.QueueSequence < claims[0]!.QueueSequence,
            "Concurrent claims must consume distinct durable sequence values.");
    }

    [Test]
    public async Task StartRun_ConcurrentWithProjectUpdate_ExactlyOneWins()
    {
        var databasePath = GetDatabasePath("start-run-vs-update-race.sqlite");
        BenchmarkProjectRecord project;
        await using (var setup = CreateContext(databasePath))
        {
            await setup.Database.EnsureDeletedAsync();
            await setup.Database.EnsureCreatedAsync();
            project = await new BenchmarkStore(setup, TimeProvider.System, NullLogger<BenchmarkStore>.Instance).CreateProjectAsync(CreateProject());
        }

        await using var startContext = CreateContext(databasePath);
        await using var updateContext = CreateContext(databasePath);
        var startStore = new BenchmarkStore(startContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var updateStore = new BenchmarkStore(updateContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);

        var startTask = RaceAsync(() => startStore.StartRunAsync(CreateRun(project)));
        var updateTask = RaceAsync(() => updateStore.UpdateProjectAsync(project.Id, project.Version, CreateProject(project.Id) with
        {
            Name = "Updated"
        }));
        var results = await Task.WhenAll(startTask, updateTask).WaitAsync(TimeSpan.FromSeconds(30));
        var (startWon, startConflict) = results[0];
        var (updateWon, updateConflict) = results[1];

        AssertEx.True(startWon ^ updateWon, "Exactly one concurrent writer must win the project version race.");
        if (!startWon)
        {
            AssertEx.Equal("VersionConflict", AssertEx.NotNull(startConflict).Code);
        }

        if (!updateWon)
        {
            AssertEx.Equal("VersionConflict", AssertEx.NotNull(updateConflict).Code);
        }

        await using var verifyContext = CreateContext(databasePath);
        var verifyStore = new BenchmarkStore(verifyContext, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var runCount = await verifyStore.CountRunsAsync(project.Id);
        var finalProject = AssertEx.NotNull(await verifyStore.GetProjectAsync(project.Id));
        if (startWon)
        {
            AssertEx.Equal(expected: 1, runCount);
            AssertEx.NotNull(await verifyStore.ClaimNextAsync(), "The winning StartRun must leave claimable primary work.");
            AssertEx.Equal("Benchmark", finalProject.Name, "A losing project update must not persist.");
        }
        else
        {
            AssertEx.Equal(expected: 0, runCount);
            AssertEx.Null(await verifyStore.ClaimNextAsync(), "A losing StartRun must not insert a claimable work item.");
            AssertEx.Equal("Updated", finalProject.Name);
        }
    }

    [Test]
    public async Task RecoverOnStartup_FailsRunningPhasesAndKeepsQueuedWork()
    {
        var databasePath = GetDatabasePath("recovery.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var projectA = await store.CreateProjectAsync(CreateProject());
        var primaryRun = await store.StartRunAsync(CreateRun(projectA));
        var primaryClaim = AssertEx.NotNull(await store.ClaimNextAsync());

        var (projectB, revisionB) = await CreateJudgeProjectAsync(store);
        var judgeRun = await store.StartRunAsync(CreateRun(projectB));
        var judgePrimaryClaim = AssertEx.NotNull(await store.ClaimNextAsync());
        var primarySucceeded = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = judgeRun.Id,
            ExpectedWorkVersion = judgePrimaryClaim.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 1,
            EffectiveContextTokens = 4096,
            DurationMs = 10,
            TotalTokens = null,
            TokensPerSecond = null,
            JudgeAttempt = JudgeSeed(revisionB)
        });
        var judgeClaim = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(BenchmarkWorkKind.Judge, judgeClaim.Kind);
        var queuedProject = await store.CreateProjectAsync(CreateProject());
        var queuedRun = await store.StartRunAsync(CreateRun(queuedProject));

        var recovered = await store.RecoverRunsOnStartupAsync();
        AssertEx.Equal(expected: 2, recovered.Count);
        var primaryAfter = AssertEx.NotNull(await store.GetRunAsync(primaryRun.Id));
        AssertEx.Equal(BenchmarkPrimaryStatus.Failed, primaryAfter.PrimaryStatus);
        AssertEx.Equal(BenchmarkRunJudgeStates.None, primaryAfter.Judge?.State);
        AssertEx.Equal(primaryRun.LastStreamSequence + 1, primaryAfter.LastStreamSequence);
        var judgeAfter = AssertEx.NotNull(await store.GetRunAsync(judgeRun.Id));
        AssertEx.Equal(BenchmarkPrimaryStatus.Succeeded, judgeAfter.PrimaryStatus);
        AssertEx.Equal(BenchmarkRunJudgeStates.Failed, judgeAfter.Judge?.State);
        AssertEx.Equal(primarySucceeded.LastStreamSequence + 1, judgeAfter.LastStreamSequence);
        AssertBytes(primarySucceeded.OutputPartsJson!.Value.Span, judgeAfter.OutputPartsJson!.Value.Span);
        AssertEx.Empty(await store.RecoverRunsOnStartupAsync());
        var queuedClaim = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(queuedRun.Id, queuedClaim.RunId);
        _ = primaryClaim;
    }

    [Test]
    public async Task RecoverOnStartup_CancelRequestedRunningPrimaryBecomesCancelled()
    {
        var databasePath = GetDatabasePath("recovery-cancel-requested.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var claim = AssertEx.NotNull(await store.ClaimNextAsync());
        var requested = await store.CancelAsync(run.Id, claim.Run.Version);

        var recovered = await store.RecoverRunsOnStartupAsync();

        AssertEx.Equal(1, recovered.Count);
        var after = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        AssertEx.Equal(BenchmarkPrimaryStatus.Cancelled, after.PrimaryStatus);
        AssertEx.Equal(BenchmarkRunJudgeStates.None, after.Judge?.State);
        AssertEx.Equal(requested.LastStreamSequence + 1, after.LastStreamSequence);
        AssertEx.Null(after.PrimaryErrorMessage);
        AssertEx.Null(await store.ClaimNextAsync());
    }

    [Test]
    public async Task CancelQueuedPrimary_TerminalizesWorkAndSkipsPendingJudge()
    {
        var databasePath = GetDatabasePath("cancel-queued.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));

        var cancelled = await store.CancelAsync(run.Id, run.Version);

        AssertEx.Equal(BenchmarkPrimaryStatus.Cancelled, cancelled.PrimaryStatus);
        AssertEx.Equal(BenchmarkRunJudgeStates.None, cancelled.Judge?.State);
        AssertEx.Null(await store.ClaimNextAsync(), "Cancelled primary work must not remain claimable and no judge work may be inserted.");
    }

    [Test]
    public async Task CancelJudge_WhenAlreadyCancelled_ReturnsCurrentRunWithoutVersionConflict()
    {
        var databasePath = GetDatabasePath("cancel-judge-idempotent.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var judge = await CreateRunningJudgeAsync(store);

        var cancelled = await store.CancelAsync(judge.RunId, judge.Run.Version);
        var repeated = await store.CancelAsync(judge.RunId, judge.Run.Version);

        AssertEx.Equal(BenchmarkRunJudgeStates.Cancelled, repeated.Judge?.State);
        AssertEx.Equal(cancelled.Version, repeated.Version);
    }

    [Test]
    public async Task JudgeTerminalization_PersistsLatestStreamSequenceForSuccessFailureAndCancellation()
    {
        var databasePath = GetDatabasePath("judge-cursors.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);

        var successful = await CreateRunningJudgeAsync(store);
        var success = await store.MarkJudgeSucceededAsync(new BenchmarkJudgeSuccessCommand
        {
            RunId = successful.RunId,
            ExpectedWorkVersion = successful.Version,
            JudgeResultJson = Encoding.UTF8.GetBytes("{}"),
            LastStreamSequence = 12
        });
        var failing = await CreateRunningJudgeAsync(store);
        var failure = await store.MarkJudgeFailedAsync(failing.RunId, failing.Version, "safe", lastStreamSequence: 22);
        var cancelling = await CreateRunningJudgeAsync(store);
        var cancelled = await store.MarkJudgeCancelledAsync(cancelling.RunId, cancelling.Version, lastStreamSequence: 32);

        AssertEx.Equal(12L, success.LastStreamSequence);
        AssertEx.Equal(22L, failure.LastStreamSequence);
        AssertEx.Equal(32L, cancelled.LastStreamSequence);
        AssertEx.Equal(BenchmarkRunJudgeStates.Succeeded, success.Judge?.State);
        AssertEx.Equal(BenchmarkRunJudgeStates.Failed, failure.Judge?.State);
        AssertEx.Equal(BenchmarkRunJudgeStates.Cancelled, cancelled.Judge?.State);
    }

    [Test]
    public async Task JudgeCompletion_AfterUserScoreUpdate_UsesWorkCasAndPreservesBothResults()
    {
        var databasePath = GetDatabasePath("judge-score-race.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var judge = await CreateRunningJudgeAsync(store);

        var scored = await store.SetUserScoreAsync(judge.RunId, 5, judge.Run.Version);
        var completed = await store.MarkJudgeSucceededAsync(new BenchmarkJudgeSuccessCommand
        {
            RunId = judge.RunId,
            ExpectedWorkVersion = judge.Version,
            JudgeResultJson = Encoding.UTF8.GetBytes("{\"score\":4}"),
            LastStreamSequence = 41
        });

        AssertEx.Equal(expected: 5, completed.UserScore);
        AssertEx.Equal(BenchmarkRunJudgeStates.Succeeded, completed.Judge?.State);
        AssertEx.True(completed.Version > scored.Version);
    }

    [Test]
    public async Task PrimaryCompletion_AfterCancellationRequest_ReconcilesToCancelled()
    {
        var databasePath = GetDatabasePath("primary-cancel-race.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var primary = AssertEx.NotNull(await store.ClaimNextAsync());

        _ = await store.CancelAsync(run.Id, primary.Run.Version);
        var completed = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = primary.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 9,
            EffectiveContextTokens = 4096,
            DurationMs = 10,
            TotalTokens = null,
            TokensPerSecond = null
        });

        AssertEx.Equal(BenchmarkPrimaryStatus.Cancelled, completed.PrimaryStatus);
        AssertEx.Equal(BenchmarkRunJudgeStates.None, completed.Judge?.State);
        AssertEx.Null(completed.OutputPartsJson);
        AssertEx.Null(await store.ClaimNextAsync(), "Cancellation must not leave primary or judge work claimable.");
    }

    [Test]
    public async Task StartRun_FreezeCommitGuardRejectsInsideTransactionWithoutInsertingRows()
    {
        var databasePath = GetDatabasePath("freeze-guard.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var guard = new RejectingFreezeCommitGuard();

        var exception = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() =>
            store.StartRunAsync(CreateRun(project) with
            {
                FreezeCommitGuard = guard
            }));

        AssertEx.Equal("FreezeDependencyChanged", exception.Code);
        AssertEx.True(guard.WasCalled, "The dependency guard must execute before persistence mutation.");
        AssertEx.Equal(expected: 0, await store.CountRunsAsync(project.Id));
        AssertEx.Null(await store.ClaimNextAsync(), "A rejected freeze must not leave primary work behind.");
    }

    [Test]
    public async Task EncryptedFields_RawSqlContainsCiphertextAndFreshContextRoundTrips()
    {
        var databasePath = GetDatabasePath("encrypted.sqlite");
        var task = Encoding.UTF8.GetBytes("secret-core-task");
        var snapshot = Encoding.UTF8.GetBytes("secret-runtime-snapshot");
        var output = Encoding.UTF8.GetBytes("secret-output-parts");
        var judge = Encoding.UTF8.GetBytes("secret-judge-result");
        Guid projectId;
        Guid runId;
        Guid attemptId;
        await using (var context = CreateContext(databasePath))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
            var project = await store.CreateProjectAsync(CreateProject() with
            {
                CoreTaskJson = task
            });
            var activation = await store.ActivateJudgePolicyAsync(project.Id, project.Version, PolicyBytes, PolicyHash);
            project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            var run = await store.StartRunAsync(CreateRun(project) with
            {
                RuntimeSnapshotJson = snapshot
            });
            var primary = AssertEx.NotNull(await store.ClaimNextAsync());
            var primaryDone = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
            {
                RunId = run.Id,
                ExpectedWorkVersion = primary.Run.Version,
                OutputPartsJson = output,
                LastStreamSequence = 1,
                EffectiveContextTokens = 4096,
                DurationMs = 4,
                TotalTokens = 1,
                TokensPerSecond = 250,
                JudgeAttempt = JudgeSeed(activation.Revision)
            });
            var judgeWork = AssertEx.NotNull(await store.ClaimNextAsync());
            attemptId = judgeWork.JudgeAttemptId!.Value;
            _ = await store.MarkJudgeSucceededAsync(new BenchmarkJudgeSuccessCommand
            {
                RunId = run.Id,
                ExpectedWorkVersion = judgeWork.Version,
                JudgeResultJson = judge,
                LastStreamSequence = 5,
                Score = 61
            });
            projectId = project.Id;
            runId = run.Id;
            _ = primaryDone;
        }

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            AssertCiphertext(await ReadProjectCoreTaskAsync(connection, projectId), task);
            AssertCiphertext(await ReadRunRuntimeSnapshotAsync(connection, runId), snapshot);
            AssertCiphertext(await ReadRunOutputAsync(connection, runId), output);
            AssertCiphertext(await ReadAttemptResultAsync(connection, attemptId), judge);
        }

        await using var fresh = CreateContext(databasePath);
        var freshStore = new BenchmarkStore(fresh, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var reloadedProject = AssertEx.NotNull(await freshStore.GetProjectAsync(projectId));
        AssertBytes(task, reloadedProject.CoreTaskJson.Span);
        var reloaded = AssertEx.NotNull(await freshStore.GetRunAsync(runId));
        AssertBytes(snapshot, reloaded.RuntimeSnapshotJson.Span);
        AssertBytes(output, reloaded.OutputPartsJson!.Value.Span);
        var attempt = AssertEx.NotNull(await freshStore.GetJudgeAttemptAsync(attemptId));
        AssertBytes(judge, attempt.ResultJson!.Value.Span);
        AssertEx.Equal<int?>(61, AssertEx.NotNull(reloaded.Judge).Score, "The run's judge view reads the attempt's score.");
    }

    [Test]
    public async Task ListRuns_PagesInTheDatabaseAndReturnsNoEncryptedPayloads()
    {
        var databasePath = GetDatabasePath("list-runs-paging.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var created = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            created.Add((await store.StartRunAsync(CreateRun(project) with
            {
                PrimaryLaunchIntent = new BenchmarkRunLaunchIntent
                {
                    Variant = "cuda",
                    KvCacheType = "q8_0",
                    KvCacheTypeSource = "auto",
                    KvAutoReason = null,
                    FlashAttentionMode = "on",
                    IntendedLaunchIdentity = "intended",
                    IntendedExecutableSha256 = "manifest-sha"
                }
            })).Id);
        }

        var firstPage = await store.ListRunsAsync(project.Id, skip: 0, take: 2);
        var secondPage = await store.ListRunsAsync(project.Id, skip: 2, take: 2);
        var lastPage = await store.ListRunsAsync(project.Id, skip: 4, take: 2);

        AssertEx.Equal(expected: 5, firstPage.TotalCount, "TotalCount counts the project, not the page.");
        AssertEx.Equal(expected: 2, firstPage.Items.Count);
        AssertEx.Equal(expected: 1, lastPage.Items.Count);
        AssertEx.Equal(expected: 5, await store.CountRunsAsync(project.Id));
        AssertEx.Empty(firstPage.Items.Select(static run => run.Id).Intersect(secondPage.Items.Select(static run => run.Id)));

        var row = firstPage.Items[0];
        AssertEx.True(row.RuntimeSnapshotJson.IsEmpty, "The list path must not read the encrypted snapshot column.");
        AssertEx.Null(row.OutputPartsJson);
        // The summary still carries everything the list view renders — the flat columns, not the payloads.
        AssertEx.Equal("q8_0", AssertEx.NotNull(row.PrimaryLaunchIntent).KvCacheType);
        AssertEx.Equal("model.gguf", row.PrimaryModelName);
        AssertEx.Null(row.PrimaryLaunchEvidence, "A run that never launched carries no evidence block.");
    }

    [Test]
    public async Task StartRun_PersistsTheFreezeLaunchIntentForBothPhases()
    {
        var databasePath = GetDatabasePath("launch-intent.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project) with
        {
            PrimaryLaunchIntent = new BenchmarkRunLaunchIntent
            {
                Variant = "cuda",
                KvCacheType = "q8_0",
                KvCacheTypeSource = "explicit",
                KvAutoReason = null,
                FlashAttentionMode = "on",
                IntendedLaunchIdentity = "intended-primary",
                IntendedExecutableSha256 = "manifest-sha"
            }
        });

        var reloaded = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        var primary = AssertEx.NotNull(reloaded.PrimaryLaunchIntent);
        AssertEx.Equal("q8_0", primary.KvCacheType);
        AssertEx.Equal("explicit", primary.KvCacheTypeSource);
        AssertEx.Null(primary.KvAutoReason);
        AssertEx.Equal("intended-primary", primary.IntendedLaunchIdentity);
        AssertEx.Null(reloaded.PrimaryLaunchEvidence, "A run that has not launched carries no evidence.");
    }

    [Test]
    public async Task StartRun_PersistsTheLaunchIdentitySchemeAndALegacyNullRoundTrips()
    {
        // A row frozen under a scheme records it; a row frozen before the column existed round-trips as NULL rather
        // than failing to load, and the cutover guard is what reads that NULL as scheme 1.
        var databasePath = GetDatabasePath("launch-identity-scheme.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());

        var stamped = await store.StartRunAsync(CreateRun(project) with
        {
            PrimaryLaunchIntent = new BenchmarkRunLaunchIntent
            {
                Variant = "cuda",
                KvCacheType = "q8_0",
                KvCacheTypeSource = "explicit",
                KvAutoReason = null,
                FlashAttentionMode = "on",
                IntendedLaunchIdentity = "intended-stamped",
                IntendedExecutableSha256 = "manifest-sha",
                LaunchIdentityScheme = 2
            }
        });
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var legacy = await store.StartRunAsync(CreateRun(project) with
        {
            PrimaryLaunchIntent = new BenchmarkRunLaunchIntent
            {
                Variant = "cuda",
                KvCacheType = "q8_0",
                KvCacheTypeSource = "explicit",
                KvAutoReason = null,
                FlashAttentionMode = "on",
                IntendedLaunchIdentity = "intended-legacy",
                IntendedExecutableSha256 = "manifest-sha"
            }
        });

        var reloadedStamped = AssertEx.NotNull(await store.GetRunAsync(stamped.Id));
        var reloadedLegacy = AssertEx.NotNull(await store.GetRunAsync(legacy.Id));

        AssertEx.Equal<int?>(expected: 2, AssertEx.NotNull(reloadedStamped.PrimaryLaunchIntent).LaunchIdentityScheme);
        AssertEx.Null(AssertEx.NotNull(reloadedLegacy.PrimaryLaunchIntent).LaunchIdentityScheme,
            "a row frozen before the scheme column existed must load with a NULL scheme, not fail.");
    }

    [Test]
    public async Task StartRun_WithoutAFreezeIntent_LeavesTheLegacyColumnsNull()
    {
        var databasePath = GetDatabasePath("launch-intent-legacy.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));

        var reloaded = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        AssertEx.Null(reloaded.PrimaryLaunchIntent);
        AssertEx.Null(reloaded.PrimaryLaunchEvidence);
    }

    [Test]
    public async Task MarkPrimaryLaunchReady_WritesOnceEncryptsThePayloadsAndSurvivesTerminalizationAndRecovery()
    {
        var databasePath = GetDatabasePath("launch-ready.sqlite");
        Guid runId;
        var receipt = Encoding.UTF8.GetBytes("{\"receiptVersion\":1}");
        var environment = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");
        await using (var context = CreateContext(databasePath))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
            var project = await store.CreateProjectAsync(CreateProject());
            var run = await store.StartRunAsync(CreateRun(project));
            runId = run.Id;
            var work = AssertEx.NotNull(await store.ClaimNextAsync());
            var versionBefore = AssertEx.NotNull(await store.GetRunAsync(runId)).Version;

            AssertEx.True(await store.MarkPrimaryLaunchReadyAsync(runId, work.QueueSequence, work.Version, Receipt(receipt, environment)),
                "The first checkpoint on a running work item must be accepted.");
            AssertEx.False(await store.MarkPrimaryLaunchReadyAsync(runId, work.QueueSequence, work.Version, Receipt(receipt, environment, "other-hash")),
                "The checkpoint is insert-if-null: a second call must not overwrite it.");

            var afterCheckpoint = AssertEx.NotNull(await store.GetRunAsync(runId));
            AssertEx.Equal(versionBefore, afterCheckpoint.Version, "Recording evidence must not move the run version.");
            AssertEx.Equal(BenchmarkPrimaryStatus.Running, afterCheckpoint.PrimaryStatus);
            var evidence = AssertEx.NotNull(afterCheckpoint.PrimaryLaunchEvidence);
            AssertEx.Equal("receipt-hash", evidence.ReceiptHash);
            AssertEx.Equal("cuda", evidence.EffectiveBackend);
            AssertEx.Equal<int?>(33, evidence.PlacementOffloaded);
            AssertEx.Equal("exe-sha", evidence.ExecutableSha256);
            AssertEx.Equal<bool?>(true, evidence.HasAuxAssets);
            AssertBytes(receipt, evidence.ReceiptJson!.Value.Span);
            AssertBytes(environment, evidence.EnvironmentFactsJson!.Value.Span);

            _ = await store.MarkPrimaryFailedAsync(runId, work.Version, "spawn failed", 5);
            AssertEx.NotNull(AssertEx.NotNull(await store.GetRunAsync(runId)).PrimaryLaunchEvidence, "Terminalizing must not clear the evidence.");
        }

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            AssertCiphertext(await ReadRunLaunchReceiptAsync(connection, runId), receipt);
            AssertCiphertext(await ReadRunEnvironmentFactsAsync(connection, runId), environment);
        }

        await using var fresh = CreateContext(databasePath);
        var freshStore = new BenchmarkStore(fresh, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        _ = await freshStore.RecoverRunsOnStartupAsync();
        var recovered = AssertEx.NotNull(await freshStore.GetRunAsync(runId));
        AssertBytes(receipt, AssertEx.NotNull(recovered.PrimaryLaunchEvidence).ReceiptJson!.Value.Span);
    }

    [Test]
    public async Task MarkPrimaryLaunchReady_RefusesRecoveredWorkAndAnotherRunsWorkItem()
    {
        var databasePath = GetDatabasePath("launch-ready-negatives.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var first = await store.StartRunAsync(CreateRun(project));
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var second = await store.StartRunAsync(CreateRun(project));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(first.Id, claimed.RunId);
        var receipt = Receipt(Encoding.UTF8.GetBytes("{}"), Encoding.UTF8.GetBytes("{}"));

        // A restart failed this work item ("Interrupted by application restart."), which is neither Running nor a
        // cancellation successor — the process that comes back must not be able to backfill evidence onto it.
        _ = await store.RecoverRunsOnStartupAsync();
        AssertEx.False(await store.MarkPrimaryLaunchReadyAsync(claimed.RunId, claimed.QueueSequence, claimed.Version, receipt),
            "Recovered (Failed) work must refuse a launch checkpoint.");

        AssertEx.False(await store.MarkPrimaryLaunchReadyAsync(second.Id, claimed.QueueSequence, claimed.Version, receipt),
            "A work item belonging to another run must never carry this run's evidence.");
        AssertEx.Null(AssertEx.NotNull(await store.GetRunAsync(first.Id)).PrimaryLaunchEvidence);
        AssertEx.Null(AssertEx.NotNull(await store.GetRunAsync(second.Id)).PrimaryLaunchEvidence);
    }

    [Test]
    public async Task MarkJudgeLaunchReady_AcceptsTheCancellationSuccessorVersionAndRefusesEverythingElse()
    {
        var databasePath = GetDatabasePath("launch-ready-cas.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var judgeWork = await CreateRunningJudgeAsync(store);
        var receipt = Receipt(Encoding.UTF8.GetBytes("{}"), Encoding.UTF8.GetBytes("{}"));
        var run = AssertEx.NotNull(await store.GetRunAsync(judgeWork.RunId));

        var attemptId = judgeWork.JudgeAttemptId!.Value;

        AssertEx.False(await store.MarkJudgeLaunchReadyAsync(attemptId, judgeWork.QueueSequence + 100, judgeWork.Version, receipt, "cohort-key"),
            "A checkpoint naming a work item that does not exist must be refused.");
        AssertEx.False(await store.MarkJudgeLaunchReadyAsync(attemptId, judgeWork.QueueSequence, judgeWork.Version + 2, receipt, "cohort-key"),
            "Only the claimed version and its cancellation successor are accepted.");
        AssertEx.False(await store.MarkPrimaryLaunchReadyAsync(judgeWork.RunId, judgeWork.QueueSequence, judgeWork.Version, receipt),
            "A primary checkpoint must not land on the judge's work item.");
        AssertEx.Null(AssertEx.NotNull(await store.GetJudgeAttemptAsync(attemptId)).LaunchEvidence);

        // An operator cancellation terminalizes the judge work item, bumping its version by exactly one; the launch
        // that was already coming up must still be able to record what it did.
        _ = await store.CancelAsync(judgeWork.RunId, run.Version);
        AssertEx.True(await store.MarkJudgeLaunchReadyAsync(attemptId, judgeWork.QueueSequence, judgeWork.Version, receipt, "cohort-key"),
            "A cancelled work item at the successor version is the proven cancel-first ordering.");
        var persistedAttempt = AssertEx.NotNull(await store.GetJudgeAttemptAsync(attemptId));
        AssertEx.NotNull(persistedAttempt.LaunchEvidence);
        AssertEx.Equal("cohort-key", persistedAttempt.JudgeExecutionKey, "The cohort key is written in the same insert-if-null checkpoint.");
        AssertEx.Equal(BenchmarkRunJudgeStates.Cancelled, AssertEx.NotNull(AssertEx.NotNull(await store.GetRunAsync(judgeWork.RunId)).Judge).State);
    }

    [Test]
    public async Task EncryptedField_CiphertextSubstitutionFailsAad()
    {
        var databasePath = GetDatabasePath("aad.sqlite");
        Guid substitutedRunId;
        await using (var context = CreateContext(databasePath))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
            var project = await store.CreateProjectAsync(CreateProject());
            var first = await store.StartRunAsync(CreateRun(project));
            project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
            var second = await store.StartRunAsync(CreateRun(project));
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE benchmark_runs SET runtime_snapshot_json = (SELECT runtime_snapshot_json FROM benchmark_runs WHERE id = {first.Id}) WHERE id = {second.Id}");
            substitutedRunId = second.Id;
        }

        await using var fresh = CreateContext(databasePath);
        _ = await AssertEx.ThrowsAsync<AuthenticationTagMismatchException>(() =>
            new BenchmarkStore(fresh, TimeProvider.System, NullLogger<BenchmarkStore>.Instance).GetRunAsync(substitutedRunId));
    }

    [Test]
    public async Task ModelOrigin_NullAndExactLowercaseValues_RoundTrip()
    {
        var databasePath = GetDatabasePath("model-origin-roundtrip.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var withoutOrigin = await store.StartRunAsync(CreateRun(project) with
        {
            PrimaryModelOrigin = null
        });
        project = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var huggingFace = await store.StartRunAsync(CreateRun(project) with
        {
            PrimaryModelOrigin = LocalModelOrigin.HuggingFace
        });

        AssertEx.Null(AssertEx.NotNull(await store.GetRunAsync(withoutOrigin.Id)).PrimaryModelOrigin);
        AssertEx.Equal(LocalModelOrigin.HuggingFace, AssertEx.NotNull(await store.GetRunAsync(huggingFace.Id)).PrimaryModelOrigin);
    }

    [Test]
    public async Task ModelOrigin_UnknownEnumValue_FailsClosed()
    {
        var databasePath = GetDatabasePath("model-origin-enum.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());

        var exception = await AssertEx.ThrowsAsync<DbUpdateException>(() =>
            store.StartRunAsync(CreateRun(project) with
            {
                PrimaryModelOrigin = (LocalModelOrigin)999
            }));

        AssertEx.True(exception.GetBaseException() is InvalidOperationException invalidOperation
                      && invalidOperation.Message == "Unknown benchmark model origin enum value.",
            "EF may wrap conversion failures, but the exact strict origin converter must remain the root cause.");
    }

    [Test]
    [Arguments("HuggingFace")]
    [Arguments("IMPORTED")]
    [Arguments("unknown")]
    public async Task ModelOrigin_UnknownOrCaseVariantDatabaseValue_FailsClosed(string persistedValue)
    {
        var databasePath = GetDatabasePath($"model-origin-db-{persistedValue}.sqlite");
        Guid runId;
        await using (var context = CreateContext(databasePath))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
            var project = await store.CreateProjectAsync(CreateProject());
            runId = (await store.StartRunAsync(CreateRun(project))).Id;
            _ = await context.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = ON;");
            _ = await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE benchmark_runs SET primary_model_origin = {persistedValue} WHERE id = {runId}");
        }

        await using var fresh = CreateContext(databasePath);
        _ = await AssertEx.ThrowsAsync<InvalidOperationException>(() => new BenchmarkStore(fresh, TimeProvider.System, NullLogger<BenchmarkStore>.Instance).GetRunAsync(runId));
    }

    [Test]
    public async Task StartRuns_InsertsTheWholeGroupInQueueOrderAndBumpsTheVersionOnce()
    {
        var databasePath = GetDatabasePath("start-runs-group.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var groupId = Guid.NewGuid();
        var commands = Enumerable.Range(0, 3)
                                 .Select(index => CreateRun(project) with
                                 {
                                     RepeatGroupId = groupId,
                                     RepeatIndex = index,
                                     IsWarmup = index == 0
                                 })
                                 .ToArray();

        var created = await store.StartRunsAsync(commands, project.Version);

        AssertEx.Equal(expected: 3, created.Count);
        AssertEx.True(created.Select(static run => run.Id).SequenceEqual(commands.Select(static command => command.RunId)),
            "The records come back in the order the commands were given.");

        // The group's judge state is materialized from ONE batched read rather than a query per run, so each record has
        // to be checked against the single-run path: a mis-keyed lookup would hand every record the first run's derived
        // view and still produce the right count and order. The warm-up is the discriminator — only it carries a rank
        // exclusion reason — so this fails loudly if the shared result is applied to the wrong run.
        foreach (var record in created)
        {
            var single = AssertEx.NotNull(await store.GetRunAsync(record.Id));
            AssertEx.Equal(single.Judge, record.Judge, $"Run {record.Id} must derive the same judge view as the single-run path.");
            AssertEx.Equal(single.QualityScore, record.QualityScore, $"Run {record.Id} must derive the same quality score as the single-run path.");
            AssertEx.Equal(single.QualityScoreSource, record.QualityScoreSource, $"Run {record.Id} must derive the same score source as the single-run path.");
        }

        AssertEx.Equal(BenchmarkRunJudgeStates.ReasonWarmup,
            AssertEx.NotNull(created[0].Judge).RankExclusionReason,
            "The warm-up run of the group must come back excluded from ranking.");
        AssertEx.True(created.Skip(1).All(static run => AssertEx.NotNull(run.Judge).RankExclusionReason == BenchmarkRunJudgeStates.ReasonNoScore),
            "The rest of the group is merely unscored, not excluded as warm-ups — the batched read must not smear one view across the group.");

        // ONE compare-and-swap for the group, so the version moves by exactly the number of runs created — which is
        // what lets a batch caller chain the next cell's expected version off the returned count.
        AssertEx.Equal<long>(project.Version + 3, AssertEx.NotNull(await store.GetProjectAsync(project.Id)).Version);

        // FIFO by queue sequence is what makes a repeat group run back-to-back: warm-up first, then 1..N.
        var claimOrder = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            claimOrder.Add(AssertEx.NotNull(await store.ClaimNextAsync()).RunId);
        }

        AssertEx.True(claimOrder.SequenceEqual(commands.Select(static command => command.RunId)),
            "The queue must hand the group back in the order it was inserted.");
    }

    [Test]
    public async Task StartRuns_WhenTheProjectVersionMovedUnderTheCaller_CreatesNoRunAtAll()
    {
        // The whole point of the atomic insert. Per-run inserts chaining their CAS on a predecessor let a concurrent
        // writer land mid-group: the caller saw a VersionConflict and got no ids, while the runs already inserted
        // stayed queued and went on to occupy the exclusive llama-server slot. Re-submitting then produced 7 runs for
        // a 5-run request.
        var databasePath = GetDatabasePath("start-runs-conflict.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var commands = Enumerable.Range(0, 5).Select(_ => CreateRun(project)).ToArray();

        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => store.StartRunsAsync(commands, project.Version + 1));

        AssertEx.Equal(expected: 0, await store.CountRunsAsync(project.Id), "A refused group must leave nothing queued.");
        AssertEx.Equal<long>(project.Version, AssertEx.NotNull(await store.GetProjectAsync(project.Id)).Version);
        AssertEx.Null(await store.ClaimNextAsync(), "A refused group must enqueue no work.");
    }

    [Test]
    public async Task StartRuns_WhenTheFreezeDependencyChanged_CreatesNoRunAndAsksTheGuardOnce()
    {
        var databasePath = GetDatabasePath("start-runs-guard.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());

        // One guard instance shared by the group, exactly as the freeze service builds it — re-running its dependency
        // read once per repeat would be N identical round trips for one answer.
        var guard = new CountingFreezeCommitGuard();
        var commands = Enumerable.Range(0, 4)
                                 .Select(_ => CreateRun(project) with
                                 {
                                     FreezeCommitGuard = guard
                                 })
                                 .ToArray();

        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => store.StartRunsAsync(commands, project.Version));

        AssertEx.Equal(expected: 1, guard.Calls, "A shared guard is evaluated once per group.");
        AssertEx.Equal(expected: 0, await store.CountRunsAsync(project.Id), "A refused group must leave nothing queued.");
    }

    [Test]
    public async Task MarkPrimarySucceeded_PersistsToolRollup()
    {
        var databasePath = GetDatabasePath("tool-rollup.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());

        var succeeded = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 1,
            EffectiveContextTokens = 4096,
            DurationMs = 5000,
            TotalTokens = null,
            TokensPerSecond = null,
            ToolCallCount = 3,
            ToolTimeMs = 4100
        });

        AssertEx.Equal<int?>(3, succeeded.ToolCallCount);
        AssertEx.Equal<long?>(4100, succeeded.ToolTimeMs);
        var readBack = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        AssertEx.Equal<int?>(3, readBack.ToolCallCount, "The rollup is a flat column, read back without decrypting the parts.");
        AssertEx.Equal<long?>(4100, readBack.ToolTimeMs);
    }

    [Test]
    public async Task Page_CarriesTheToolRollup()
    {
        var databasePath = GetDatabasePath("tool-rollup-page.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 1,
            EffectiveContextTokens = 4096,
            DurationMs = 5000,
            TotalTokens = null,
            TokensPerSecond = null,
            ToolCallCount = 3,
            ToolTimeMs = 500
        });

        var paged = (await store.ListRunsAsync(project.Id, skip: 0, take: 10)).Items.Single(item => item.Id == run.Id);
        var exported = (await store.ListAllRunsAsync(project.Id)).Items.Single(item => item.Id == run.Id);

        AssertEx.Equal<int?>(3, paged.ToolCallCount, "The paged projection is a hand-written column list; the rollup must be in it.");
        AssertEx.Equal<long?>(500, paged.ToolTimeMs);
        AssertEx.Equal<int?>(3, exported.ToolCallCount, "The CSV export reads the same projection.");
        AssertEx.Equal<long?>(500, exported.ToolTimeMs);
    }

    [Test]
    public async Task LegacyRun_ReadsNullToolRollup()
    {
        // A caller that predates the rollup names neither field: the run reads "not measured", never "no calls".
        var databasePath = GetDatabasePath("tool-rollup-legacy.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project));
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 1,
            EffectiveContextTokens = 4096,
            DurationMs = 5,
            TotalTokens = null,
            TokensPerSecond = null
        });

        var readBack = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        AssertEx.Null(readBack.ToolCallCount);
        AssertEx.Null(readBack.ToolTimeMs);
    }

    [Test]
    public async Task ReasoningColumns_RoundTripThroughEveryRunReadAndTheCells()
    {
        var databasePath = GetDatabasePath("reasoning-columns.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project) with
        {
            ReasoningBudgetTokens = 256
        });
        var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = claimed.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 1,
            EffectiveContextTokens = 4096,
            DurationMs = 5000,
            TotalTokens = null,
            TokensPerSecond = null,
            ToolCallCount = 0,
            ReasoningTokens = 255,
            AppliedReasoningBudgetTokens = 256,
            Throughput = new BenchmarkRunThroughput
            {
                SegmentCount = 1
            }
        });

        var detail = AssertEx.NotNull(await store.GetRunAsync(run.Id));
        var paged = (await store.ListRunsAsync(project.Id, skip: 0, take: 10)).Items.Single(item => item.Id == run.Id);
        var exported = (await store.ListAllRunsAsync(project.Id)).Items.Single(item => item.Id == run.Id);
        var cell = (await store.ListCellsAsync(project.Id)).Cells.Single();

        foreach (var read in new[]
                 {
                     detail,
                     paged,
                     exported
                 })
        {
            AssertEx.Equal<int?>(256, read.ReasoningBudgetTokens, "every run read carries the frozen budget flat");
            AssertEx.Equal<int?>(255, read.ReasoningTokens);
            AssertEx.Equal<int?>(256, read.AppliedReasoningBudgetTokens);
        }

        AssertEx.Equal<int?>(256, cell.ReasoningBudgetTokens, "a cell names the budget its runs were frozen with");
        var item = cell.Items.Single();
        AssertEx.Equal<int?>(255, item.ReasoningTokens);
        AssertEx.Equal<int?>(256, item.AppliedReasoningBudgetTokens);
        AssertEx.Equal<int?>(0, item.ToolCallCount);
        AssertEx.Equal<int?>(1, item.SegmentCount, "the readouts gate on it");
        AssertEx.Equal<long?>(5000, item.DurationMs);
    }

    [Test]
    public async Task ToolOfferDigest_RoundTripsThroughEveryRunReadAndStaysNullWhenNotFrozen()
    {
        var databasePath = GetDatabasePath("tool-offer-digest.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var digest = new string('d', 64);
        var runs = await store.StartRunsAsync([
                CreateRun(project) with
                {
                    ToolOfferDigest = digest
                },
                CreateRun(project)
            ],
            project.Version);

        await AssertEveryReadAsync(runs[0].Id, digest);
        await AssertEveryReadAsync(runs[1].Id, expected: null);

        async Task AssertEveryReadAsync(Guid runId, string? expected)
        {
            var detail = AssertEx.NotNull(await store.GetRunAsync(runId));
            var paged = (await store.ListRunsAsync(project.Id, skip: 0, take: 10)).Items.Single(item => item.Id == runId);
            var exported = (await store.ListAllRunsAsync(project.Id)).Items.Single(item => item.Id == runId);
            foreach (var read in new[]
                     {
                         detail,
                         paged,
                         exported
                     })
            {
                AssertEx.Equal(expected, read.ToolOfferDigest, "every run read carries the frozen tool offer's digest flat; an unstamped run stays unknown");
            }
        }
    }

    [Test]
    public async Task ReasoningColumns_ACancelledPrimaryKeepsTheFrozenBudgetAndNoMeasurement()
    {
        var databasePath = GetDatabasePath("reasoning-columns-cancel.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var run = await store.StartRunAsync(CreateRun(project) with
        {
            ReasoningBudgetTokens = 512
        });
        var primary = AssertEx.NotNull(await store.ClaimNextAsync());

        _ = await store.CancelAsync(run.Id, primary.Run.Version);
        var completed = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = primary.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 9,
            EffectiveContextTokens = 4096,
            DurationMs = 10,
            TotalTokens = null,
            TokensPerSecond = null,
            ReasoningTokens = 300,
            AppliedReasoningBudgetTokens = 512
        });

        AssertEx.Equal(BenchmarkPrimaryStatus.Cancelled, completed.PrimaryStatus);
        AssertEx.Equal<int?>(512, completed.ReasoningBudgetTokens, "the frozen budget is an input, not a measurement");
        AssertEx.Null(completed.ReasoningTokens);
        AssertEx.Null(completed.AppliedReasoningBudgetTokens);
    }

    private NodeChatDbContext CreateContext(string path) =>
        AgentDefinitionTestContextFactory.Create(path, _keyHolder);

    /// <summary>
    ///     A judge-enabled project with an active policy revision. Without one there is no revision to hang an attempt
    ///     off, and a judge work item cannot exist without an attempt.
    /// </summary>
    private static async Task<(BenchmarkProjectRecord Project, BenchmarkJudgePolicyRevisionRecord Revision)> CreateJudgeProjectAsync(BenchmarkStore store)
    {
        var project = await store.CreateProjectAsync(CreateProject());
        var activation = await store.ActivateJudgePolicyAsync(project.Id, project.Version, PolicyBytes, PolicyHash);
        return (AssertEx.NotNull(await store.GetProjectAsync(project.Id)), activation.Revision);
    }

    private static BenchmarkJudgeAttemptSeed JudgeSeed(BenchmarkJudgePolicyRevisionRecord revision) =>
        new()
        {
            ExpectedJudgePolicyRevisionId = revision.Id,
            RuntimeJson = new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes("{\"judgeRuntime\":1}"))
        };

    [Test]
    public async Task StartRuns_WithoutIdentityStamps_KeepsEveryRunItsOwnSingletonCell()
    {
        // A legacy caller names none of the task-suite identity stamps and gets exactly the pre-suite shape.
        var databasePath = GetDatabasePath("start-runs-legacy-stamps.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());

        var runs = await store.StartRunsAsync([CreateRun(project), CreateRun(project)], project.Version);

        var stored = await context.BenchmarkRuns.AsNoTracking().Where(entity => entity.ProjectId == project.Id).ToListAsync();
        AssertEx.Equal(2, stored.Count);
        AssertEx.True(stored.TrueForAll(static entity => entity.TaskItemId is null && entity.TaskItemIndex is null));
        AssertEx.True(stored.TrueForAll(static entity => entity.TaskInputHash == "v1:legacy" && entity.TaskItemSetHash == "v1:legacy"));
        AssertEx.True(stored.TrueForAll(entity => entity.CellKey == "cell:" + entity.Id.ToString("D")),
            "An unstamped run is its own singleton cell, so two freezes of one project never average together.");
        AssertEx.Equal(2, runs.Count);
    }

    [Test]
    public async Task StartRuns_WithIdentityStamps_PersistsThemVerbatim()
    {
        var databasePath = GetDatabasePath("start-runs-item-stamps.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject());
        var cellKey = "cell:" + Guid.NewGuid().ToString("D") + ":1";
        var itemIds = new[]
        {
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid()
        };

        _ = await store.StartRunsAsync([
            .. itemIds.Select((itemId, index) => CreateRun(project) with
            {
                TaskItemId = itemId,
                TaskItemIndex = index,
                CellKey = cellKey,
                TaskInputHash = "v1:item-" + index,
                TaskItemSetHash = "v1:set"
            })
        ], project.Version);

        var stored = await context.BenchmarkRuns.AsNoTracking()
                                  .Where(entity => entity.ProjectId == project.Id)
                                  .OrderBy(entity => entity.TaskItemIndex)
                                  .ToListAsync();
        AssertEx.Equal(3, stored.Count);
        AssertEx.True(stored.TrueForAll(entity => entity.CellKey == cellKey), "Three items measured together share one cell.");
        AssertEx.True(stored.Select(static entity => entity.TaskItemId).SequenceEqual(itemIds.Select(static id => (Guid?)id)));
        AssertEx.True(stored.Select(static entity => entity.TaskInputHash).SequenceEqual(["v1:item-0", "v1:item-1", "v1:item-2"], StringComparer.Ordinal));
        AssertEx.True(stored.TrueForAll(static entity => entity.TaskItemSetHash == "v1:set"));
    }

    [Test]
    public async Task Fidelity_IsQueuedOncePerCell_NotOncePerTaskItem()
    {
        // Perplexity and KL divergence measure the model file against a corpus, not the task, so every item of one
        // cell would otherwise queue an identical measurement — N times the GPU hours, and for KLD N times ~25 GB of
        // base logits, to produce N copies of one number.
        var databasePath = GetDatabasePath("fidelity-per-cell.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var project = await store.CreateProjectAsync(CreateProject() with
        {
            FidelityEnabled = true
        });
        var cellKey = "cell:" + Guid.NewGuid().ToString("D") + ":1";
        var runs = await store.StartRunsAsync([
            .. Enumerable.Range(0, 3).Select(index => CreateRun(project) with
            {
                TaskItemId = Guid.NewGuid(),
                TaskItemIndex = index,
                CellKey = cellKey,
                TaskInputHash = "v1:item-" + index,
                TaskItemSetHash = "v1:set"
            })
        ], project.Version);

        var marked = await context.BenchmarkRuns.AsNoTracking()
                                  .Where(entity => entity.ProjectId == project.Id && entity.FidelityStatus == "skipped")
                                  .CountAsync();
        AssertEx.Equal(2, marked, "Only the lowest-indexed item of the cell carries the measurement; the rest are marked skipped.");

        // Drain all three primaries: only the measured one may seed a fidelity attempt.
        for (var drained = 0; drained < runs.Count; drained++)
        {
            var claimed = AssertEx.NotNull(await store.ClaimNextAsync());
            _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
            {
                RunId = claimed.RunId,
                ExpectedWorkVersion = claimed.Run.Version,
                OutputPartsJson = Encoding.UTF8.GetBytes("[{\"text\":\"answer\"}]"),
                LastStreamSequence = 7,
                EffectiveContextTokens = 4096,
                DurationMs = 100,
                TotalTokens = 12,
                TokensPerSecond = 120
            });
        }

        var attempts = await context.BenchmarkFidelityAttempts.AsNoTracking().CountAsync();
        AssertEx.Equal(1, attempts, "One cell, one fidelity measurement.");

        // And the sweep that measures existing runs must agree with the seed, or it re-adds what freeze excluded.
        var frozen = AssertEx.NotNull(await store.GetProjectAsync(project.Id));
        var change = await store.UpdateProjectFidelityAsync(project.Id, frozen.Version,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = true,
                FidelityKldEnabled = false,
                FidelityChunks = null,
                FidelityKldBaseModelName = null,
                FidelityKldBaseFingerprint = null
            },
            measureExisting: true);
        AssertEx.Empty(change.EnqueuedRunIds, "The sweep re-expresses the same rule; the cell is already measured.");
    }

    [Test]
    public async Task CountRunsByProject_AnswersEveryProjectFromOneGroupedCount()
    {
        var databasePath = GetDatabasePath("count-runs-by-project.sqlite");
        await using var context = CreateContext(databasePath);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new BenchmarkStore(context, TimeProvider.System, NullLogger<BenchmarkStore>.Instance);
        var busy = await store.CreateProjectAsync(CreateProject());
        var quiet = await store.CreateProjectAsync(CreateProject());
        var untouched = await store.CreateProjectAsync(CreateProject());
        for (var index = 0; index < 3; index++)
        {
            // The first run freezes the project, so each start needs the version the previous one left behind.
            busy = AssertEx.NotNull(await store.GetProjectAsync(busy.Id));
            _ = await store.StartRunAsync(CreateRun(busy));
        }

        _ = await store.StartRunAsync(CreateRun(quiet));

        var counts = await store.CountRunsByProjectAsync();

        AssertEx.Equal(expected: 3, counts[busy.Id]);
        AssertEx.Equal(expected: 1, counts[quiet.Id]);
        AssertEx.False(counts.ContainsKey(untouched.Id),
            "A project with no runs has no row to group, so it is absent rather than present with a zero.");
        // The grouped count is the per-project count, for every project — the listing swapped one for the other.
        AssertEx.Equal(await store.CountRunsAsync(busy.Id), counts[busy.Id]);
        AssertEx.Equal(await store.CountRunsAsync(quiet.Id), counts[quiet.Id]);
        AssertEx.Equal(expected: 0, await store.CountRunsAsync(untouched.Id));
    }

    private static BenchmarkProjectInput CreateProject(Guid? id = null) =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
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

    private static async Task<BenchmarkClaimedWork> CreateRunningJudgeAsync(BenchmarkStore store)
    {
        var (project, revision) = await CreateJudgeProjectAsync(store);
        var run = await store.StartRunAsync(CreateRun(project));
        var primary = AssertEx.NotNull(await store.ClaimNextAsync());
        _ = await store.MarkPrimarySucceededAsync(new BenchmarkPrimarySuccessCommand
        {
            RunId = run.Id,
            ExpectedWorkVersion = primary.Run.Version,
            OutputPartsJson = Encoding.UTF8.GetBytes("[]"),
            LastStreamSequence = 10,
            EffectiveContextTokens = 4096,
            DurationMs = 1,
            TotalTokens = null,
            TokensPerSecond = null,
            JudgeAttempt = JudgeSeed(revision)
        });
        var judge = AssertEx.NotNull(await store.ClaimNextAsync());
        AssertEx.Equal(BenchmarkWorkKind.Judge, judge.Kind);
        AssertEx.True(judge.JudgeAttemptId is not null, "Claimed judge work must name the attempt it judges.");
        return judge;
    }

    private static BenchmarkLaunchReceiptCommand Receipt(byte[] receiptJson, byte[] environmentJson, string receiptHash = "receipt-hash") =>
        new()
        {
            ReceiptJson = Encoding.UTF8.GetString(receiptJson),
            EnvironmentFactsJson = Encoding.UTF8.GetString(environmentJson),
            EnvironmentFactsHash = "environment-hash",
            ReceiptHash = receiptHash,
            EffectiveLaunchIdentity = "effective-identity",
            EffectiveBackend = "cuda",
            PlacementOffloaded = 33,
            PlacementTotal = 33,
            ExecutableSha256 = "exe-sha",
            HasAuxAssets = true,
            KvCacheTypeSource = "auto"
        };

    private static async Task<byte[]> ReadRunLaunchReceiptAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT primary_launch_receipt_json FROM benchmark_runs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<byte[]> ReadRunEnvironmentFactsAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT primary_environment_facts_json FROM benchmark_runs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<byte[]> ReadProjectCoreTaskAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT core_task_json FROM benchmark_projects WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<byte[]> ReadRunRuntimeSnapshotAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT runtime_snapshot_json FROM benchmark_runs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<byte[]> ReadRunOutputAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT output_parts_json FROM benchmark_runs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static async Task<byte[]> ReadAttemptResultAsync(SqliteConnection connection, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT result_json FROM benchmark_judge_attempts WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private static void AssertCiphertext(byte[] actual, byte[] plaintext)
    {
        AssertEx.False(actual.AsSpan().SequenceEqual(plaintext), "Raw SQL must return ciphertext.");
        AssertEx.False(Encoding.UTF8.GetString(actual).Contains(Encoding.UTF8.GetString(plaintext), StringComparison.Ordinal), "Ciphertext must not contain plaintext fragments.");
    }

    private static void AssertBytes(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual) =>
        AssertEx.True(actual.SequenceEqual(expected), "Byte payload should round-trip exactly.");

    private static async Task<(bool Won, BenchmarkConflictException? Conflict)> RaceAsync(Func<Task> action)
    {
        try
        {
            await action();
            return (true, null);
        }
        catch (BenchmarkConflictException exception)
        {
            return (false, exception);
        }
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }

    /// <summary>Runs a write from another connection just before the next paged rows query, once.</summary>
    private sealed class RunBeforeTheRowsRead : DbCommandInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            // The rows query is the only one that pages (OFFSET); the ranking, revision and count reads come before it.
            if (Action is { } action && command.CommandText.Contains("OFFSET", StringComparison.Ordinal))
            {
                Action = null;
                await action();
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class RejectingFreezeCommitGuard : IBenchmarkFreezeCommitGuard
    {
        public bool WasCalled { get; private set; }

        public Task<bool> IsCurrentAsync(CancellationToken cancellationToken)
        {
            WasCalled = true;
            return Task.FromResult(false);
        }
    }

    private sealed class CountingFreezeCommitGuard : IBenchmarkFreezeCommitGuard
    {
        public int Calls { get; private set; }

        public Task<bool> IsCurrentAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(false);
        }
    }
}
