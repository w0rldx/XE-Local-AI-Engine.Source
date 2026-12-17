namespace XE_Local_AI_Engine.Tests.Integration;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmKnowledgeTests
{
    private const string Collection = "TEAM";
    private const string Audience = "NodeKnowledge";

    [Test]
    public async Task AContinuingSession_CannotPromoteAnotherParticipantsPrivateInput()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(services, owner);
        var id = detail.WorkspaceId;
        var revision = AssertEx.NotNull(detail.State.Tasks[1].Result);
        await SeedAsync(services.GetRequiredService<IKnowledgeDocumentBlobStore>());
        var adopted = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var note = await service.CommandAsync(owner, id, CommandFor(revision, adopted.Sequence, "Remember"), Token);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, CommandFor(revision, note.Sequence, "Promote", Collection, Audience, true), Token));
        AssertEx.Empty((await service.GetAsync(owner, id, Token)).State.Promotions);
    }

    [Test]
    public async Task PrivateNotes_AreReferencesUntilAnOwnerReleasesOneExactRevision()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(services, owner);
        var id = detail.WorkspaceId;
        var revision = AssertEx.NotNull(detail.State.Tasks[1].Result);
        var blobs = services.GetRequiredService<IKnowledgeDocumentBlobStore>();
        var catalog = services.GetRequiredService<IKnowledgeDocumentCatalogService>();
        await SeedAsync(blobs);
        var note = CommandFor(revision, detail.Version, "Remember");
        var version = (await service.CommandAsync(owner, id, note, Token)).Sequence;
        AssertEx.Equal(Collection, (await service.GetAsync(owner, id, Token)).KnowledgeDestinations.Single());
        AssertEx.Equal(1, (await catalog.ListAsync(Collection, Token)).Count);

        var release = CommandFor(revision, version, "Promote", Collection, Audience, true);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.CommandAsync(Guid.NewGuid(), id, release, Token));
        foreach (var destination in new string?[]
                 {
                     null,
                     " ",
                     "DEFAULT",
                     "new",
                     "TEAM ",
                     "UNLISTED",
                     "../test"
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
                service.CommandAsync(owner, id, CommandFor(revision, version, "Promote", destination, Audience, true), Token));
        }

        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, CommandFor(revision, version, "Promote", Collection, "Private", true), Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, CommandFor(revision, version, "Promote", Collection, Audience), Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, CommandFor(revision, version, "Promote", Collection, Audience, true, "wrong"), Token));
        AssertEx.Equal(1, (await catalog.ListAsync(Collection, Token)).Count);

        var receipt = await service.CommandAsync(owner, id, release, Token);
        AssertEx.Equal(receipt.Sequence, (await service.CommandAsync(owner, id, release, Token)).Sequence);
        var visible = await service.GetAsync(owner, id, Token);
        var published = visible.State.Promotions.Single();
        AssertEx.Equal("Stored", published.Status);
        AssertEx.False(published.Duplicate);
        AssertEx.Equal(published.Id, published.DocumentId);
        AssertEx.Equal(revision.Id, published.Release.RevisionId);
        AssertEx.Equal("completed draft", Encoding.UTF8.GetString(AssertEx.NotNull(await blobs.ReadBytesAsync(published.Id, Token))));
        var provenance = await catalog.ListAsync(Collection, "swarm", published.Id.ToString("N"), Token);
        AssertEx.Equal(published.Id, provenance.Single().DocumentId);

        _ = await service.CommandAsync(owner, id, CommandFor(revision, visible.Version, "Promote", Collection, Audience, true), Token);
        var twice = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(2, twice.State.Promotions.Count);
        AssertEx.True(twice.State.Promotions[1].Duplicate);
        AssertEx.Equal(published.Id, twice.State.Promotions[1].DocumentId);
        AssertEx.Equal(2, (await catalog.ListAsync(Collection, Token)).Count);

        _ = await service.CommandAsync(owner, id, CommandFor(revision, twice.Version, "WithdrawNote"), Token);
        var removed = await service.GetAsync(owner, id, Token);
        AssertEx.True(removed.State.Notes.Single().Withdrawn);
        AssertEx.NotNull(await blobs.ReadBytesAsync(published.Id, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(owner, id, CommandFor(revision, removed.Version, "Promote", Collection, Audience, true), Token));
        AssertEx.True(await services.GetRequiredService<IKnowledgeDocumentPurgeService>().PurgeAsync(published.Id, Token));
        AssertEx.True((await service.GetAsync(owner, id, Token)).State.Promotions.All(item => item.IndexStatus == "Deleted"));
    }

    [Test]
    public async Task Reconciliation_RequiresTheClaimedPublicationToStopFirst()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (writer, _, detail) = await CompletedAsync(services, owner);
        await SeedAsync(services.GetRequiredService<IKnowledgeDocumentBlobStore>());
        var id = detail.WorkspaceId;
        var source = AssertEx.NotNull(detail.State.Tasks[1].Result);
        var saved = await writer.CommandAsync(owner, id, CommandFor(source, detail.Version, "Remember"), Token);
        var release = CommandFor(source, saved.Sequence, "Promote", Collection, Audience, true);
        var signals = services.GetRequiredService<SwarmSignals>();
        using var stop = new CancellationTokenSource();
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();

        void HoldClaim(object? sender, SwarmUpdateEventArgs update)
        {
            if (update.WorkspaceId == id && update.Version == saved.Sequence + 1)
            {
                claimed.TrySetResult();
                AssertEx.True(resume.Wait(TestBudgets.Contended));
            }
        }

        await using var second = host.Factory.Services.CreateAsyncScope();
        var reader = second.ServiceProvider.GetRequiredService<SwarmService>();
        signals.Updated += HoldClaim;
        var publishing = Task.Run(() => writer.CommandAsync(owner, id, release, stop.Token), Token);
        SwarmCommand reconcile;
        try
        {
            await claimed.Task.WaitAsync(TestBudgets.Contended);
            var active = await reader.GetAsync(owner, id, Token);
            var pending = active.State.Promotions.Single();
            AssertEx.Equal("Dispatching", pending.Status);
            reconcile = new SwarmCommand
            {
                OperationId = Guid.NewGuid(),
                ExpectedVersion = active.Version,
                Action = "ReconcilePromotion",
                PromotionId = pending.Id
            };
            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => reader.CommandAsync(owner, id, reconcile, Token));
            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => reader.CommandAsync(owner, id,
                CommandFor(source, active.Version, "Promote", Collection, Audience, true), Token));
        }
        finally
        {
            signals.Updated -= HoldClaim;
            await stop.CancelAsync();
            resume.Set();
            _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => publishing.WaitAsync(TestBudgets.Contended));
        }

        AssertEx.Equal("Indeterminate", (await reader.GetAsync(owner, id, Token)).State.Promotions.Single().Status);
        _ = await reader.CommandAsync(owner, id, reconcile, Token);
        AssertEx.Equal("Reconciled", (await reader.GetAsync(owner, id, Token)).State.Promotions.Single().Status);
        AssertEx.Equal(1, (await services.GetRequiredService<IKnowledgeDocumentCatalogService>().ListAsync(Collection, Token)).Count);
    }

    [Test]
    public async Task DisabledPromotion_AndARevokedSourceDoNotLeakOrIndexPrivateFindings()
    {
        await using var host = await StartAsync(manual: true, enableReleases: false);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(services, owner);
        await SeedAsync(services.GetRequiredService<IKnowledgeDocumentBlobStore>());
        var id = detail.WorkspaceId;
        var task = detail.State.Tasks[1];
        var revision = AssertEx.NotNull(task.Result);
        _ = await service.CommandAsync(owner, id, CommandFor(revision, detail.Version, "Remember"), Token);
        var noted = await service.GetAsync(owner, id, Token);
        AssertEx.Empty(noted.KnowledgeDestinations);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, CommandFor(revision, noted.Version, "Promote", Collection, Audience, true), Token));
        _ = await service.CommandAsync(owner, id,
            Command("Revoke", noted.Version, task.ParticipantId, sender: detail.State.Tasks[0].ParticipantId), Token);
        var revoked = await service.GetAsync(owner, id, Token);
        AssertEx.True(revoked.State.Notes.Single().Withdrawn);
        AssertEx.Empty(revoked.State.Promotions);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, revision.Id, Token));
        AssertEx.Equal(1, (await services.GetRequiredService<IKnowledgeDocumentCatalogService>().ListAsync(Collection, Token)).Count);
    }

    private static async Task SeedAsync(IKnowledgeDocumentBlobStore blobs)
    {
        var bytes = "public fixture"u8.ToArray();
        _ = await blobs.AddAsync(new KnowledgeDocumentInput
        {
            DocumentId = Guid.NewGuid(),
            OriginalFileName = "note.txt",
            MimeType = "text/plain",
            Extension = ".txt",
            Content = bytes,
            SizeBytes = bytes.Length,
            ContentHash = Convert.ToHexString(SHA256.HashData(bytes)),
            CollectionId = Collection,
            EmbeddingModel = Model
        }, Token);
    }

    private static SwarmCommand CommandFor(SwarmRevision revision, long version, string action, string? collection = null,
        string? audience = null, bool retain = false, string? hash = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            Action = action,
            ExpectedVersion = version,
            Knowledge = new SwarmKnowledgeRequest
            {
                Kind = "Finding",
                RevisionId = revision.Id,
                ContentHash = hash ?? revision.ContentHash!,
                CollectionId = collection,
                Audience = audience,
                RetainCopy = retain
            }
        };
}
