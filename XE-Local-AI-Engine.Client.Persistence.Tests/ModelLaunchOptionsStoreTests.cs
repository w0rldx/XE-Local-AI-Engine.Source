namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

[Category(TestCategories.Integration)]
public sealed class ModelLaunchOptionsStoreTests : IDisposable
{
    private readonly INodeSqliteKeyHolder _keyHolder = new NullNodeSqliteKeyHolder();
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }

        _keyHolder.Dispose();
    }

    [Test]
    public async Task UpsertAsync_ThenReadBackInNewContext_RoundTripsBothValuesIncludingNull()
    {
        var databasePath = GetDatabasePath("roundtrip.sqlite");
        await using (var writeContext = await CreateDatabaseAsync(databasePath))
        {
            await new ModelLaunchOptionsStore(writeContext, TimeProvider.System).UpsertAsync("qwen3:Q4_K_M", threads: 4, threadsBatch: null);
        }

        await using var readContext = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        var row = AssertEx.NotNull(await new ModelLaunchOptionsStore(readContext, TimeProvider.System).GetAsync("qwen3:Q4_K_M"));

        AssertEx.Equal(4, row.Threads);
        AssertEx.Null(row.ThreadsBatch, "An unset value stays automatic.");
        AssertEx.True(row.UpdatedAtUtc > 0, "Upsert should stamp an updated-at time.");
    }

    [Test]
    public async Task UpsertAsync_Twice_ReplacesTheRow_AndTheKeyIsCaseInsensitive()
    {
        await using var context = await CreateDatabaseAsync(GetDatabasePath("replace.sqlite"));
        var store = new ModelLaunchOptionsStore(context, TimeProvider.System);

        await store.UpsertAsync("Qwen3:Q4_K_M", threads: 4, threadsBatch: 6);
        await store.UpsertAsync("qwen3:q4_k_m", threads: null, threadsBatch: 2);

        var row = AssertEx.NotNull(await store.GetAsync("QWEN3:Q4_K_M"));
        AssertEx.Null(row.Threads, "The second write replaces the whole set.");
        AssertEx.Equal(2, row.ThreadsBatch);
    }

    [Test]
    public async Task DeleteAsync_RemovesTheRow_AndReportsWhetherOneExisted()
    {
        await using var context = await CreateDatabaseAsync(GetDatabasePath("delete.sqlite"));
        var store = new ModelLaunchOptionsStore(context, TimeProvider.System);
        await store.UpsertAsync("qwen3:Q4_K_M", threads: 4, threadsBatch: 4);

        AssertEx.True(await store.DeleteAsync("qwen3:Q4_K_M"));
        AssertEx.Null(await store.GetAsync("qwen3:Q4_K_M"), "A reset model has no stored options.");
        AssertEx.False(await store.DeleteAsync("qwen3:Q4_K_M"), "Deleting a missing row is a no-op.");
    }

    private async Task<NodeChatDbContext> CreateDatabaseAsync(string databasePath)
    {
        // The model_launch_options table holds no encrypted columns, so the non-encrypting migration factory is used.
        var context = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, _keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        return context;
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }
}
