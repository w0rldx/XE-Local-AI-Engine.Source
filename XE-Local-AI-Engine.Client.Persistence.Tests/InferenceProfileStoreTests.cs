namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

[Category(TestCategories.Integration)]
public sealed class InferenceProfileStoreTests : IDisposable
{
    private const string MachineKey = "machine-7f3a";
    private const string ModelName = "qwen3:Q4_K_M";
    private const int ChatRole = 0;
    private const string Backend = "cuda";

    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task Profile_CreateExplored_ThenReExploreAtNewCtx_OverwritesSingleConfig()
    {
        var databasePath = GetDatabasePath("profile-reexplore-overwrite.sqlite");
        using var keyHolder = CreateKeyHolder();

        await using var context = CreateContext(databasePath, keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();

        var store = new InferenceProfileStore(context, TimeProvider.System);

        var first = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 4_096));
        AssertEx.Equal(InferenceProfileStatus.Explored, first.Status);
        AssertEx.Equal(expected: 4_096, first.CtxSize);

        var second = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 8_192));

        // Latest explore wins for the single live config: same row id, overwritten ctx.
        AssertEx.Equal(first.Id, second.Id);
        AssertEx.Equal(expected: 8_192, second.CtxSize);

        var byKey = AssertEx.NotNull(await store.GetByKeyAsync(MachineKey, ModelName, ChatRole, Backend));
        AssertEx.Equal(expected: 8_192, byKey.CtxSize);

        var all = await store.ListAsync();
        AssertEx.Equal(expected: 1, all.Count);
    }

    [Test]
    public async Task Profile_MarkFrozen_TransitionsExploredToFrozen()
    {
        var databasePath = GetDatabasePath("profile-mark-frozen.sqlite");
        using var keyHolder = CreateKeyHolder();

        await using var context = CreateContext(databasePath, keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();

        var store = new InferenceProfileStore(context, TimeProvider.System);
        var explored = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 4_096));
        AssertEx.Equal(InferenceProfileStatus.Explored, explored.Status);

        var benchmarkSnapshotId = Guid.NewGuid();
        var frozen = AssertEx.NotNull(await store.MarkFrozenAsync(explored,
            benchmarkSnapshotId,
            globalFreeVramAtFreezeBytes: 6_200_000_000,
            processBudgetVramAtFreezeBytes: 7_000_000_000) as InferenceProfileFreezeResult.Frozen).Profile;

        AssertEx.Equal(InferenceProfileStatus.Frozen, frozen.Status);
        AssertEx.Equal(benchmarkSnapshotId, frozen.BenchmarkSnapshotId);
        AssertEx.Equal(expected: 6_200_000_000L, frozen.GlobalFreeVramAtFreezeBytes);
        AssertEx.Equal(expected: 7_000_000_000L, frozen.ProcessBudgetVramAtFreezeBytes);

        // The freeze gate only promotes an Explored row — a second freeze of an already-frozen row is rejected.
        _ = AssertEx.NotNull(await store.MarkFrozenAsync(explored,
            Guid.NewGuid(),
            globalFreeVramAtFreezeBytes: 1,
            processBudgetVramAtFreezeBytes: 2) as InferenceProfileFreezeResult.NotExplored);

        // Freezing an unknown id says so, apart from the wrong-state answer above.
        _ = AssertEx.NotNull(await store.MarkFrozenAsync(explored with
            {
                Id = Guid.NewGuid()
            },
            Guid.NewGuid(),
            globalFreeVramAtFreezeBytes: null,
            processBudgetVramAtFreezeBytes: null) as InferenceProfileFreezeResult.NotFound);
    }

    [Test]
    public async Task Profile_FreezeRefusesAReplacementDraftInAnotherContext()
    {
        var path = GetDatabasePath("replacement.sqlite");
        using var key = CreateKeyHolder();
        await using var first = CreateContext(path, key);
        await first.Database.EnsureCreatedAsync();
        var store = new InferenceProfileStore(first, TimeProvider.System);
        var original = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 4_096));
        await using var other = CreateContext(path, key);
        var current = await new InferenceProfileStore(other, TimeProvider.System).CreateOrUpdateExploredAsync(CreateInput(ctxSize: 8_192));

        AssertEx.Equal(original.Id, current.Id);
        var result = await store.MarkFrozenAsync(original, Guid.NewGuid(), 2_000, 3_000);
        var saved = (await store.ListAsync()).Single();
        AssertEx.Equal(8_192, saved.CtxSize);
        AssertEx.Equal(InferenceProfileStatus.Explored, saved.Status);
        AssertEx.Null(saved.BenchmarkSnapshotId);
        AssertEx.True(result is InferenceProfileFreezeResult.DraftChanged);
    }

    [Test]
    public async Task Profile_ReExploreAfterAnotherContextFrozeClearsAllFreezeEvidence()
    {
        var path = GetDatabasePath("reexplore.sqlite");
        using var key = CreateKeyHolder();
        await using var first = CreateContext(path, key);
        await first.Database.EnsureCreatedAsync();
        var store = new InferenceProfileStore(first, TimeProvider.System);
        var original = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 4_096));
        await using var other = CreateContext(path, key);
        var second = new InferenceProfileStore(other, TimeProvider.System);
        var result = await second.MarkFrozenAsync(original, Guid.NewGuid(), 2_000, 3_000);
        AssertEx.True(result is InferenceProfileFreezeResult.Frozen);

        var next = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 8_192));
        var saved = (await second.ListAsync()).Single();
        AssertEx.Equal(next, saved);
        AssertEx.Equal(8_192, saved.CtxSize);
        AssertEx.Equal(InferenceProfileStatus.Explored, saved.Status);
        AssertEx.Null(saved.BenchmarkSnapshotId);
        AssertEx.Null(saved.GlobalFreeVramAtFreezeBytes);
        AssertEx.Null(saved.ProcessBudgetVramAtFreezeBytes);
    }

    [Test]
    public async Task Profile_MarkStale_SetsStaleStatus()
    {
        var databasePath = GetDatabasePath("profile-mark-stale.sqlite");
        using var keyHolder = CreateKeyHolder();

        await using var context = CreateContext(databasePath, keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();

        var store = new InferenceProfileStore(context, TimeProvider.System);
        var explored = await store.CreateOrUpdateExploredAsync(CreateInput(ctxSize: 4_096));
        _ = await store.MarkFrozenAsync(explored,
            Guid.NewGuid(),
            globalFreeVramAtFreezeBytes: 5_000_000_000,
            processBudgetVramAtFreezeBytes: 5_500_000_000);

        var stale = AssertEx.NotNull(await store.MarkStaleAsync(explored.Id));
        AssertEx.Equal(InferenceProfileStatus.Stale, stale.Status);

        var byKey = AssertEx.NotNull(await store.GetByKeyAsync(MachineKey, ModelName, ChatRole, Backend));
        AssertEx.Equal(InferenceProfileStatus.Stale, byKey.Status);

        AssertEx.Null(await store.MarkStaleAsync(Guid.NewGuid()));
    }

    [Test]
    public async Task Benchmark_PersistsAllNewMetricAndReproCols_RoundTrip()
    {
        var databasePath = GetDatabasePath("benchmark-new-cols-roundtrip.sqlite");
        using var keyHolder = CreateKeyHolder();

        Guid snapshotId;
        await using (var writeContext = CreateContext(databasePath, keyHolder))
        {
            await writeContext.Database.EnsureDeletedAsync();
            await writeContext.Database.EnsureCreatedAsync();

            var snapshotStore = new ModelFitSnapshotStore(writeContext, TimeProvider.System);
            var benchmarkStore = new ModelFitBenchmarkStore(writeContext);

            var snapshot = await snapshotStore.CreateRunningAsync(new ModelFitSnapshotInput
            {
                ApprovedImageId = "llmfit-recommender-0-9-30",
                Operation = ModelFitOperation.Benchmark,
                UseCase = null,
                ProviderName = "llama-server",
                ModelName = ModelName,
                Status = ModelFitRunStatus.Queued,
                StartedAtUtc = null
            });
            snapshotId = snapshot.Id;

            var inserted = await benchmarkStore.ReplaceForSnapshotAsync(snapshot.Id,
            [
                new ModelFitBenchmarkInput
                {
                    ModelName = ModelName,
                    ProviderName = "llama-server",
                    TokensPerSecond = 42.0,
                    TtftMs = 12.0,
                    TotalLatencyMs = 200.0,
                    Runs = 3,
                    RawJson = """{"tps":42.0}""",
                    DiagnosticsJson = null,
                    PpTokensPerSecond = 512.0,
                    CacheHitRate = 0.83,
                    ToolLoopMs = 95.0,
                    VramLoadBytes = 6_100_000_000,
                    VramAfterBytes = 6_050_000_000,
                    LlamacppBuild = "b9692",
                    Quant = "Q4_K_M",
                    CtxSize = 8_192,
                    KvType = "q8_0",
                    Backend = Backend,
                    MachineKey = MachineKey,
                    NGpuLayers = 33,
                    TensorSplit = "0.5,0.5",
                    OverrideTensor = "exps=CPU"
                }
            ]);

            AssertEx.Equal(expected: 1, inserted);
        }

        await using var readContext = CreateContext(databasePath, keyHolder);
        var readStore = new ModelFitBenchmarkStore(readContext);

        var rows = await readStore.ListForSnapshotAsync(snapshotId);
        AssertEx.Equal(expected: 1, rows.Count);

        var row = rows[0];
        AssertEx.Equal(expected: 512.0, row.PpTokensPerSecond);
        AssertEx.Equal(expected: 0.83, row.CacheHitRate);
        AssertEx.Equal(expected: 95.0, row.ToolLoopMs);
        AssertEx.Equal(expected: 6_100_000_000L, row.VramLoadBytes);
        AssertEx.Equal(expected: 6_050_000_000L, row.VramAfterBytes);
        AssertEx.Equal("b9692", row.LlamacppBuild);
        AssertEx.Equal("Q4_K_M", row.Quant);
        AssertEx.Equal(expected: 8_192, row.CtxSize);
        AssertEx.Equal("q8_0", row.KvType);
        AssertEx.Equal(Backend, row.Backend);
        AssertEx.Equal(MachineKey, row.MachineKey);
        AssertEx.Equal(expected: 33, row.NGpuLayers);
        AssertEx.Equal("0.5,0.5", row.TensorSplit);
        AssertEx.Equal("exps=CPU", row.OverrideTensor);
    }

    private static InferenceProfileInput CreateInput(int ctxSize)
    {
        return new InferenceProfileInput
        {
            MachineKey = MachineKey,
            ModelName = ModelName,
            Role = ChatRole,
            Backend = Backend,
            LlamacppBuild = "b9692",
            Quant = "Q4_K_M",
            CtxSize = ctxSize,
            NGpuLayers = 33,
            TensorSplit = null,
            OverrideTensor = "exps=CPU",
            KvTypeK = null,
            KvTypeV = null,
            FlashAttn = false,
            NParams = 7_600_000_000,
            IsMoe = false,
            ExpertCount = null,
            LaunchPolicyFingerprintVersion = 1,
            LaunchPolicyFingerprint = "c7047b7426098004d6b49f5df8f036404399578f2c962cd33549008708241281"
        };
    }

    private static NodeChatDbContext CreateContext(string databasePath, INodeSqliteKeyHolder keyHolder)
    {
        return AgentDefinitionTestContextFactory.Create(databasePath, keyHolder);
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }

    private static INodeSqliteKeyHolder CreateKeyHolder()
    {
        return new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
    }
}
