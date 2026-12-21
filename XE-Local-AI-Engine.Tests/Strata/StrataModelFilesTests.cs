namespace XE_Local_AI_Engine.Tests.Strata;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class StrataModelFilesTests
{
    private static readonly StrataRecipe Recipe = StrataRecipe.Qwen36;

    [Test]
    public async Task Listing_ShowsOnlyUnclaimedPreparationDirectoriesWithoutFollowingLinks()
    {
        using var root = new TempDirectory("xe-strata");
        var files = Files(root.Path, "node");
        var current = Published(Guid.NewGuid());
        var owned = await SeedAsync(files, current);
        var old = files.DirectoryFor(current with
        {
            Key = new string('b', 64)
        });
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(old + "-other");
        Directory.CreateSymbolicLink(files.DirectoryFor(current with
        {
            Slot = Guid.NewGuid()
        }), old);

        var names = files.UnrecordedDirectories([files.DirectoryFor(current)]);
        AssertEx.Equal(".strata/" + Path.GetFileName(old), names.Single());
        AssertEx.True(File.Exists(owned));
        AssertEx.True(Directory.Exists(old));
    }

    [Test]
    public async Task Preparation_SharedReadersPreventRemovalAndReplacement()
    {
        using var root = new TempDirectory("xe-strata");
        var files = Files(root.Path, "node");
        await using var shared = files.Hold(Recipe, exclusive: false);
        await using var second = Files(root.Path, "other").Hold(Recipe, exclusive: false);
        _ = await AssertEx.ThrowsAsync<ModelOperationNotSupportedByProviderException>(() => files.RemoveRegistrationAsync(Recipe, CancellationToken.None));
        _ = AssertEx.Throws<ModelOperationNotSupportedByProviderException>(() => files.Hold(Recipe, exclusive: true).Dispose());
    }

    [Test]
    public async Task Detach_PreservesSharedRegistrationUntilLastRemoval_AndNeverTouchesTheSource()
    {
        using var root = new TempDirectory("xe-strata");
        var source = Path.Combine(root.Path, "original.gguf");
        await File.WriteAllTextAsync(source, "original");
        var first = Files(root.Path, "first");
        var second = Files(root.Path, "second");
        var item = Published(Guid.NewGuid(), Guid.NewGuid());
        var owned = await SeedAsync(first, item);
        await first.SaveAsync(Recipe, Record(item.Consumers[0]), CancellationToken.None);
        await second.SaveAsync(Recipe, Record(item.Consumers[1]), CancellationToken.None);

        AssertEx.True(await first.RemoveRegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.True(File.Exists(owned));
        AssertEx.Null(await first.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Equal(item.Consumers[1], AssertEx.NotNull(await second.PublishedAsync(Recipe, CancellationToken.None)).Consumers.Single());
        AssertEx.True(await second.RemoveRegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.False(File.Exists(owned));
        AssertEx.Equal("original", await File.ReadAllTextAsync(source));
        AssertEx.False(await second.RemoveRegistrationAsync(Recipe, CancellationToken.None));
    }

    [Test]
    public async Task Removal_RequiresTheCurrentPublicationAndPreservesASurvivingSource()
    {
        using var root = new TempDirectory("xe-strata");
        var registry = Substitute.For<IGgufModelRegistry>();
        var files = Files(root.Path, "node", registry);
        var item = Published(Guid.NewGuid());
        var owned = await SeedAsync(files, item);
        var source = Path.Combine(root.Path, "alias.gguf");
        await File.WriteAllTextAsync(source, "survivor");
        var alias = new GgufModelRegistryEntry
        {
            ModelName = "alias",
            RepoId = "local/test",
            Quant = "UD-Q4_K_M",
            SourceRevision = "local",
            FileName = "alias.gguf",
            LocalPath = source,
            SizeBytes = Recipe.SourceBytes,
            Sha256 = Recipe.SourceSha256,
            Role = GgufRole.Chat,
            DownloadedAtUtc = TimeProvider.System.GetUtcNow()
        };
        registry.ListAsync(Arg.Any<CancellationToken>()).Returns([alias]);
        _ = await AssertEx.ThrowsAsync<ModelOperationNotSupportedByProviderException>(() => files.PlanRemovalAsync(Recipe, null, ["alias"], CancellationToken.None));
        var ticket = AssertEx.NotNull(await files.PlanRemovalAsync(Recipe, StrataModelFiles.RemovalConfirmation(item, lastSource: true), ["alias"], CancellationToken.None));
        var keep = AssertEx.NotNull(await files.PlanRemovalAsync(Recipe, null, ["different"], CancellationToken.None));
        AssertEx.Equal(0L, keep.Bytes);
        await files.SaveAsync(Recipe, Record(item.Consumers.Single()) with
        {
            Proof = new string('b', 64)
        }, CancellationToken.None);
        await files.ReclaimAfterCommitAsync(keep, CancellationToken.None);
        var changed = AssertEx.NotNull(await files.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Equal("alias", changed.Source);
        AssertEx.Null(changed.Proof);
        AssertEx.True(File.Exists(owned));

        var verified = changed with
        {
            Proof = new string('a', 64),
            VerifiedAtUtc = TimeProvider.System.GetUtcNow()
        };
        await files.SaveAsync(Recipe, verified, CancellationToken.None);
        await files.ReclaimAfterCommitAsync(keep, CancellationToken.None);
        AssertEx.Equal(verified, await files.RegistrationAsync(Recipe, CancellationToken.None));

        registry.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        await files.ReclaimAfterCommitAsync(keep, CancellationToken.None);
        AssertEx.True(File.Exists(owned));
        await files.ReclaimAfterCommitAsync(ticket with
        {
            Slot = Guid.NewGuid()
        }, CancellationToken.None);
        AssertEx.True(File.Exists(owned));
        await files.ReclaimAfterCommitAsync(ticket, CancellationToken.None);
        await files.ReclaimAfterCommitAsync(ticket, CancellationToken.None);
        AssertEx.False(File.Exists(owned));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Cleanup_DoesNotTraverseLinksOrPurgeForeignFiles(bool symlink)
    {
        using var root = new TempDirectory("xe-strata");
        var files = Files(root.Path, "node");
        var item = Published(Guid.NewGuid());
        var owned = await SeedAsync(files, item);
        var foreign = Path.Combine(files.DirectoryFor(item), symlink ? "pack/tokenizer/token_type.json" : "private.txt");
        if (symlink)
        {
            File.CreateSymbolicLink(foreign, owned);
        }
        else
        {
            await File.WriteAllTextAsync(foreign, "external");
        }

        _ = await AssertEx.ThrowsAsync<InvalidDataException>(() => files.ReclaimAsync(Recipe, item, CancellationToken.None));
        AssertEx.True(File.Exists(owned));
        AssertEx.True(File.Exists(foreign));
        AssertEx.NotNull(await files.PublishedAsync(Recipe, CancellationToken.None));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Restart_PreservesCommittedFilesAndReclaimsOnlyIncompleteOutput(bool published)
    {
        using var root = new TempDirectory("xe-strata");
        var files = Files(root.Path, "node");
        var item = Published(Guid.NewGuid()) with
        {
            Prepared = published
        };
        var owned = await SeedAsync(files, item);
        await files.SaveAsync(Recipe, Record(item.Consumers.Single()) with
        {
            State = RuntimeArtifactState.Downloading
        }, CancellationToken.None);
        var restarted = Files(root.Path, "node");
        await restarted.RecoverAsync(Recipe, CancellationToken.None);
        await restarted.RecoverAsync(Recipe, CancellationToken.None);
        var saved = AssertEx.NotNull(await restarted.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Equal(published ? RuntimeArtifactState.Downloaded : RuntimeArtifactState.Interrupted, saved.State);
        AssertEx.Null(saved.Proof);
        AssertEx.Equal(published, File.Exists(owned));
        AssertEx.Equal(published, await restarted.PublishedAsync(Recipe, CancellationToken.None) is not null);
    }

    [Test]
    public async Task Restart_AfterDetachingOneOfTwoConsumers_DoesNotRemoveTheOther()
    {
        using var root = new TempDirectory("xe-strata");
        var files = Files(root.Path, "node");
        var item = Published(Guid.NewGuid(), Guid.NewGuid());
        var owned = await SeedAsync(files, item);
        await files.SaveAsync(Recipe, Record(item.Consumers[0]) with
        {
            State = RuntimeArtifactState.Deleting
        }, CancellationToken.None);
        await files.PublishAsync(Recipe, item with
        {
            Consumers = [item.Consumers[1]]
        }, CancellationToken.None);
        await files.RecoverAsync(Recipe, CancellationToken.None);
        AssertEx.True(File.Exists(owned));
        AssertEx.Null(await files.RegistrationAsync(Recipe, CancellationToken.None));
        AssertEx.Equal(item.Consumers[1], AssertEx.NotNull(await files.PublishedAsync(Recipe, CancellationToken.None)).Consumers.Single());
    }

    private static StrataModelFiles Files(string root, string node, IGgufModelRegistry? registry = null) =>
        new(new FakeNodeDataDirectory(Path.Combine(root, node)), GgufStoreTestInfrastructure.Options(root),
            registry ?? Substitute.For<IGgufModelRegistry>(), new ModelReferenceCleaner(Substitute.For<INodeSettingsStore>(), NullLogger<ModelReferenceCleaner>.Instance),
            Substitute.For<IServiceScopeFactory>(), NullLogger<StrataModelFiles>.Instance);

    private static StrataRegistration Record(Guid consumer) =>
        new()
        {
            Consumer = consumer,
            Source = "model",
            Key = Recipe.StorageKey,
            State = RuntimeArtifactState.Downloaded
        };

    private static StrataPublication Published(params Guid[] consumers) =>
        new()
        {
            Key = Recipe.StorageKey,
            Slot = Guid.NewGuid(),
            Prepared = true,
            Consumers = consumers
        };

    private static async Task<string> SeedAsync(StrataModelFiles files, StrataPublication item)
    {
        await files.PublishAsync(Recipe, item, CancellationToken.None);
        var directory = files.DirectoryFor(item);
        StrataModelFiles.RequirePrivateDirectory(directory);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "pack", "tokenizer")).FullName, "vocab.json");
        await File.WriteAllTextAsync(path, "derived");
        return path;
    }
}
