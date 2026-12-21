namespace XE_Local_AI_Engine.Tests.Models;

using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Tests.Chat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Deletion journal recovery against the real SQLite launch options table, whose model name key is case-insensitive.</summary>
[Category(TestCategories.Integration)]
public sealed class LocalModelDeletionCoordinatorRecoveryTests
{
    [Test]
    public async Task StartupReconcile_KeepsTheOptionsOfACaseOnlyReimport()
    {
        // The options key is NOCASE: recovery for the old casing must not delete the row a case-only re-import saved meanwhile.
        using var database = new TempDirectory("xe-options-db");
        await using var provider = await NodeChatTestProvider.BuildAsync(Path.Combine(database.Path, "node.sqlite"), pooled: false);
        await using var scope = provider.CreateAsyncScope();
        var real = new ModelLaunchOptionsStore(scope.ServiceProvider.GetRequiredService<NodeChatDbContext>(), TimeProvider.System);
        var store = Substitute.For<IModelLaunchOptionsStore>();
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => real.GetAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        store.UpsertAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
             .Returns(call => real.UpsertAsync(call.ArgAt<string>(0), call.ArgAt<int?>(1), call.ArgAt<int?>(2), call.ArgAt<CancellationToken>(3)));
        store.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(_ => Task.FromException<bool>(new IOException("database is locked")),
                 call => real.DeleteAsync(call.ArgAt<string>(0), call.ArgAt<CancellationToken>(1)));
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync(store);
        await real.UpsertAsync(context.ModelName, threads: 2, threadsBatch: null);
        var entry = AssertEx.NotNull(await context.Registry.FindAsync(context.ModelName, CancellationToken.None));
        var committed = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);
        await context.Coordinator.PurgeAfterSuccessAsync(committed, CancellationToken.None);
        var journal = Path.Combine(context.Directory.Path, ".operations", "delete", committed.OperationId.ToString("N"), "journal.json");
        AssertEx.True(File.Exists(journal), "the failed cleanup leaves the committed journal for startup recovery.");
        const string reimported = "Local/Coordinator:Q4_K_M";
        await File.WriteAllBytesAsync(context.WeightPath, [1, 3, 3, 7]);
        await context.Registry.UpsertAsync(entry with
        {
            ModelName = reimported,
            RegistryRevision = null
        }, CancellationToken.None);
        AssertEx.Empty((await context.LaunchOptions.SetAsync(reimported, LocalModelDeletionTestFixture.Threads(4), CancellationToken.None)).Errors);

        await ((ILocalModelDeletionJournalReconciler)context.Coordinator).ReconcileAsync(CancellationToken.None);

        AssertEx.Equal(4, (await real.GetAsync(reimported))?.Threads);
        AssertEx.False(File.Exists(journal), "keeping the replacement's row still completes the recovery.");
    }
}
