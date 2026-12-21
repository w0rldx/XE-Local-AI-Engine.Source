namespace XE_Local_AI_Engine.Tests.Models;

using System.Security.Cryptography;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class LocalModelDeletionCoordinatorTests
{
    [Test]
    public async Task CommitThenPurge_RemovesRegistryMapAndOperationArtifacts()
    {
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();

        var committed = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);

        AssertEx.False(File.Exists(context.WeightPath));
        AssertEx.Null(await context.Registry.FindAsync(context.ModelName, CancellationToken.None));
        AssertEx.False(context.MapStore.HasMapping(context.ModelName));
        var journal = Path.Combine(context.Directory.Path, ".operations", "delete", committed.OperationId.ToString("N"), "journal.json");
        AssertEx.True(File.Exists(journal));

        await context.Coordinator.PurgeAfterSuccessAsync(committed, CancellationToken.None);

        AssertEx.False(File.Exists(journal));
        AssertEx.False(File.Exists(Path.Combine(context.Directory.Path, committed.StageReceipt.StagedMembers.Single().QuarantineRelativePath)));
    }

    [Test]
    public async Task Purge_ForgetsTheDeletedModelsLaunchOptionsAndVerification()
    {
        // A model added again under the same name must not inherit the old threads or badge.
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        await context.Verifications.RecordPassAsync(new LlamaVerificationStore.Entry
        {
            ArtifactKey = context.ModelName,
            Role = ModelRole.Chat,
            Key = "key"
        }, CancellationToken.None);

        var committed = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);
        await context.Coordinator.PurgeAfterSuccessAsync(committed, CancellationToken.None);

        AssertEx.Null(await context.Verifications.GetAsync(context.ModelName, CancellationToken.None));
        await context.LaunchOptionsStore.Received(1).DeleteAsync(context.ModelName, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AnAddOfTheSameNameBeforeThePurge_KeepsTheNewModelsOptionsAndVerification()
    {
        // The delete's lease has ended: a re-add of the same key and its options land before the old operation purges.
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        var entry = AssertEx.NotNull(await context.Registry.FindAsync(context.ModelName, CancellationToken.None));
        var committed = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);
        context.LaunchOptionsStore.ClearReceivedCalls();
        await File.WriteAllBytesAsync(context.WeightPath, [1, 3, 3, 7]);
        await context.Registry.UpsertAsync(entry, CancellationToken.None);
        AssertEx.Empty((await context.LaunchOptions.SetAsync(context.ModelName, LocalModelDeletionTestFixture.Threads(4), CancellationToken.None)).Errors);
        await context.Verifications.RecordPassAsync(new LlamaVerificationStore.Entry
        {
            ArtifactKey = context.ModelName,
            Role = ModelRole.Chat,
            Key = "new-key"
        }, CancellationToken.None);

        await context.Coordinator.PurgeAfterSuccessAsync(committed, CancellationToken.None);

        await context.LaunchOptionsStore.Received(1).UpsertAsync(context.ModelName, 4, null, Arg.Any<CancellationToken>());
        await context.LaunchOptionsStore.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        AssertEx.Equal("new-key", (await context.Verifications.GetAsync(context.ModelName, CancellationToken.None))?.Key);
    }

    [Test]
    public async Task OptionsForADeletedModel_AreRefused()
    {
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        _ = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);

        var refusal = await AssertEx.ThrowsAsync<ArgumentException>(() => context.LaunchOptions.SetAsync(context.ModelName, LocalModelDeletionTestFixture.Threads(4), CancellationToken.None));

        AssertEx.Equal("artifactKey", refusal.ParamName);
        await context.LaunchOptionsStore.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default, default, default);
    }

    [Test]
    public async Task AnInterruptedCleanup_KeepsTheJournal_AndStartupReconcileFinishesIt()
    {
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        await context.Verifications.RecordPassAsync(new LlamaVerificationStore.Entry
        {
            ArtifactKey = context.ModelName,
            Role = ModelRole.Chat,
            Key = "key"
        }, CancellationToken.None);
        context.LaunchOptionsStore.DeleteAsync(context.ModelName, Arg.Any<CancellationToken>())
               .Returns(_ => Task.FromException<bool>(new IOException("database is locked")), _ => Task.FromResult(true));

        var committed = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);
        await context.Coordinator.PurgeAfterSuccessAsync(committed, CancellationToken.None);

        var journal = Path.Combine(context.Directory.Path, ".operations", "delete", committed.OperationId.ToString("N"), "journal.json");
        AssertEx.True(File.Exists(journal), "a cleanup that failed keeps the journal, so the next start retries it.");
        AssertEx.NotNull(await context.Verifications.GetAsync(context.ModelName, CancellationToken.None));

        await ((ILocalModelDeletionJournalReconciler)context.Coordinator).ReconcileAsync(CancellationToken.None);

        AssertEx.False(File.Exists(journal));
        await context.LaunchOptionsStore.Received(2).DeleteAsync(context.ModelName, Arg.Any<CancellationToken>());
        AssertEx.Null(await context.Verifications.GetAsync(context.ModelName, CancellationToken.None));
    }

    [Test]
    public async Task MapRemovalFailure_RestoresRegistryMapAndMember()
    {
        // The provider-map cache invalidation this test used to break is gone (routing reads no map); the map removal is
        // the step that now fails after the aliases are removed.
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        context.MapStore.FailRemovalOnCall = 1;

        _ = await AssertEx.ThrowsAsync<InvalidOperationException>(() =>
            context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None));

        AssertEx.True(File.Exists(context.WeightPath));
        AssertEx.NotNull(await context.Registry.FindAsync(context.ModelName, CancellationToken.None));
        AssertEx.True(context.MapStore.HasMapping(context.ModelName));
        var deleteRoot = Path.Combine(context.Directory.Path, ".operations", "delete");
        AssertEx.False(Directory.Exists(deleteRoot) && Directory.EnumerateFiles(deleteRoot, "journal.json", SearchOption.AllDirectories).Any());
    }

    [Test]
    public async Task RollbackFailure_SurfacesTheOriginalFailureAndRetainsTheJournal()
    {
        // The map removal fails after the weight was staged, and a file raced into the weight's original path meanwhile,
        // so the rollback cannot move the staged member back.
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        context.MapStore.FailRemovalOnCall = 1;
        context.MapStore.BeforeRemovalFails = () => File.WriteAllBytes(context.WeightPath, [8, 8, 8]);

        // The compensation failure must not become the caller's exception: the endpoint discriminates on the
        // ORIGINAL type to answer its 409, and the journal left behind is what startup recovery replays.
        var thrown = await AssertEx.ThrowsAsync<InvalidOperationException>(() =>
            context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None));

        AssertEx.Equal("injected removal failure", thrown.Message);
        var deleteRoot = Path.Combine(context.Directory.Path, ".operations", "delete");
        AssertEx.True(Directory.Exists(deleteRoot) && Directory.EnumerateFiles(deleteRoot, "journal.json", SearchOption.AllDirectories).Any(),
            "A failed rollback must retain the journal for startup recovery.");
        AssertEx.Equal("080808", Convert.ToHexString(await File.ReadAllBytesAsync(context.WeightPath)), "The rollback must not overwrite the raced-in file.");
    }

    [Test]
    public async Task ReconcileCommittedJournal_PurgesAfterSimulatedResponseCrash()
    {
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        var committed = await context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None);
        var quarantine = Path.Combine(context.Directory.Path, committed.StageReceipt.StagedMembers.Single().QuarantineRelativePath);
        AssertEx.True(File.Exists(quarantine));

        await ((ILocalModelDeletionJournalReconciler)context.Coordinator).ReconcileAsync(CancellationToken.None);
        await ((ILocalModelDeletionJournalReconciler)context.Coordinator).ReconcileAsync(CancellationToken.None);

        AssertEx.False(File.Exists(quarantine));
        var deleteRoot = Path.Combine(context.Directory.Path, ".operations", "delete");
        AssertEx.False(Directory.Exists(deleteRoot) && Directory.EnumerateFiles(deleteRoot, "journal.json", SearchOption.AllDirectories).Any());
    }

    [Test]
    public async Task CommitDelete_WhenAnAdapterAppliesToTheModel_IsRefusedWithoutMutation()
    {
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();

        // An adapter carries no weights of its own, so deleting its base would strand it permanently.
        var adapterPath = Path.Combine(context.Directory.Path, "tuned-adapter-Q4_K_M.gguf");
        await File.WriteAllBytesAsync(adapterPath, [9, 9, 9, 9]);
        await context.Registry.UpsertAsync(new GgufModelRegistryEntry
        {
            ModelName = "local/tuned:Q4_K_M",
            RepoId = "local/tuned",
            FileName = Path.GetFileName(adapterPath),
            Quant = "Q4_K_M",
            LocalPath = adapterPath,
            SizeBytes = 4,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData([9, 9, 9, 9])),
            SourceRevision = "revision",
            DownloadedAtUtc = DateTimeOffset.UnixEpoch,
            Role = GgufRole.Chat,
            AdapterFileName = Path.GetFileName(adapterPath),
            BaseModelName = context.ModelName
        }, CancellationToken.None);

        // The TYPE is the contract: ConflictExceptionHandler discriminates on it to answer 409
        // InstalledModelHasDependentAdapters instead of the 500 a bare InvalidOperationException would produce.
        _ = await AssertEx.ThrowsAsync<InstalledModelDependentAdaptersException>(() =>
            context.Coordinator.CommitDeleteAsync(context.ModelName, null, CancellationToken.None));

        AssertEx.True(File.Exists(context.WeightPath), "A refused delete must not touch the base weights.");
        AssertEx.NotNull(await context.Registry.FindAsync(context.ModelName, CancellationToken.None));
        AssertEx.True(context.MapStore.HasMapping(context.ModelName));
        var deleteRoot = Path.Combine(context.Directory.Path, ".operations", "delete");
        AssertEx.False(Directory.Exists(deleteRoot) && Directory.EnumerateFiles(deleteRoot, "journal.json", SearchOption.AllDirectories).Any(),
            "The refusal must happen before any journal is written.");
    }

    [Test]
    public async Task CommitDelete_WhenTheAdapterItselfIsDeleted_Succeeds()
    {
        await using var context = await LocalModelDeletionTestFixture.CreateContextAsync();
        var adapterPath = Path.Combine(context.Directory.Path, "tuned-adapter-Q4_K_M.gguf");
        await File.WriteAllBytesAsync(adapterPath, [9, 9, 9, 9]);
        const string adapterName = "local/tuned:Q4_K_M";
        await context.Registry.UpsertAsync(new GgufModelRegistryEntry
        {
            ModelName = adapterName,
            RepoId = "local/tuned",
            FileName = Path.GetFileName(adapterPath),
            Quant = "Q4_K_M",
            LocalPath = adapterPath,
            SizeBytes = 4,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData([9, 9, 9, 9])),
            SourceRevision = "revision",
            DownloadedAtUtc = DateTimeOffset.UnixEpoch,
            Role = GgufRole.Chat,
            AdapterFileName = Path.GetFileName(adapterPath),
            BaseModelName = context.ModelName
        }, CancellationToken.None);
        context.MapStore.Seed(adapterName);

        _ = await context.Coordinator.CommitDeleteAsync(adapterName, null, CancellationToken.None);

        AssertEx.False(File.Exists(adapterPath));
        AssertEx.True(File.Exists(context.WeightPath), "Deleting an adapter must leave its base installed.");
    }
}
