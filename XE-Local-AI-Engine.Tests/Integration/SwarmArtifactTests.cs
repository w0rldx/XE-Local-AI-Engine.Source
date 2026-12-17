namespace XE_Local_AI_Engine.Tests.Integration;

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion.Implementation;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Client.Services.WorkSessions;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.WorkSessions;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmArtifactTests
{
    [Test]
    public async Task ArchivedRestrictedAnswer_RejectsWorkSessionReleaseButPermitsOwnerDeletion()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(services, owner);
        var id = detail.WorkspaceId;
        var session = await WorkSessionTestSupport.SeedSessionAsync(services, Guid.NewGuid());
        var revision = AssertEx.NotNull(detail.State.Tasks[1].Result);
        var input = new SwarmCopy
        {
            SessionId = session.Id,
            SessionVersion = session.Version,
            SourceId = revision.Id,
            ContentHash = AssertEx.NotNull(revision.ContentHash),
            Audience = "NodeOperators"
        };
        var adopted = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var plan = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.Session).Plan;
        var retired = await service.CommandAsync(owner, id, Command("Retire", adopted.Sequence, detail.State.Participants[2].Id), Token);
        var next = await service.CommandAsync(owner, id, Plan("NextRound", retired.Sequence,
            new SwarmRoundPlan
            {
                Roles = [plan.Roles[0]]
            }), Token);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, Copy("Release", next.Sequence, input, "NodeOperators", revision.Id, "draft"), Token));
        var removed = await service.CommandAsync(owner, id, Command("Retire", next.Sequence, detail.State.Participants[1].Id), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", removed.Sequence), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(attempt, Token);
        await turns.PublishAsync(attempt, Answer("Second"), Token);
        var complete = await service.GetAsync(owner, id, Token);
        var archived = await service.CommandAsync(owner, id, Plan("NextRound", complete.Version, AssertEx.NotNull(complete.State.Session).Plan), Token);
        AssertEx.Equal(1, (await service.GetAsync(owner, id, Token)).State.Participants.Count);
        _ = await service.CommandAsync(owner, id, RevisionCommand("DeleteRevision", archived.Sequence, revision.Id), Token);
        AssertEx.True(AssertEx.NotNull((await service.RoundAsync(owner, id, 1, Token)).Tasks[1].Result).Deleted);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, revision.Id, Token));
    }

    [Test]
    public async Task CopiedDocument_UsesTheSameExtractionCapacityAsUploads()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true,
            configure: services => services.AddSingleton(_ => new DocumentExtractionAdmissionGate(1)));
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (service, _, detail) = await SingleAsync(services, owner);
        var id = detail.WorkspaceId;
        var session = await WorkSessionTestSupport.SeedSessionAsync(services, Guid.NewGuid());
        var input = await SaveAsync(services, session, "review text"u8.ToArray(), "application/octet-stream", "review.txt");
        var copy = await service.CommandAsync(owner, id, Copy("Import", detail.Version, input, "PrivateWorkspace"), Token);
        var request = Source(copy.Sequence, new SwarmSourceRequest
        {
            Kind = "WorkSession",
            RevisionId = copy.RevisionId
        });
        using (AssertEx.NotNull(await service.AdmitUploadAsync(owner, id, Token)))
        {
            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, request, Token));
            AssertEx.Equal(copy.Sequence, (await service.GetAsync(owner, id, Token)).Version);
        }

        _ = await service.CommandAsync(owner, id, request, Token);
        var saved = AssertEx.NotNull((await service.GetAsync(owner, id, Token)).State.Session).Sources.Single();
        AssertEx.Equal(copy.RevisionId, saved.FileRevisionId);
        AssertEx.Equal("review text", (await service.PartAsync(owner, id, saved.Id, 1, Token)).Text);
        using var free = AssertEx.NotNull(await service.AdmitUploadAsync(owner, id, Token));
    }

    [Test]
    public async Task NextRound_ImportKeepsTheDeletedFileHeadAsParentAndTheEarlierCopyReadable()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        var services = host.Factory.Services;
        await using var scope = services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var source = await WorkSessionTestSupport.SeedSessionAsync(services, Guid.NewGuid());
        var first = await SaveAsync(services, source, "first"u8.ToArray());
        var original = await service.CommandAsync(owner, id, Copy("Import", detail.Version, first, "PrivateWorkspace"), Token);
        var session = await WorkSessionTestSupport.ReadSessionAsync(services, source.Id);
        var second = await SaveAsync(services, session, "second"u8.ToArray());
        var removed = await service.CommandAsync(owner, id, Copy("Import", original.Sequence, second, "PrivateWorkspace"), Token);
        var deleted = await service.CommandAsync(owner, id, RevisionCommand("DeleteRevision", removed.Sequence, removed.RevisionId!.Value), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", deleted.Sequence), Token);
        var turn = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(turn, Token);
        await turns.PublishAsync(turn, Answer("Done"), Token);
        var done = await service.GetAsync(owner, id, Token);
        var next = await service.CommandAsync(owner, id, Plan("NextRound", done.Version, done.State.Session!.Plan), Token);
        var third = await SaveAsync(services, await WorkSessionTestSupport.ReadSessionAsync(services, source.Id), "third"u8.ToArray());
        var receipt = await service.CommandAsync(owner, id, Copy("Import", next.Sequence, third, "PrivateWorkspace"), Token);
        var copies = (await service.GetAsync(owner, id, Token)).State.Files;
        AssertEx.Equal(2, copies.Count);
        AssertEx.Equal(copies[0].ArtifactId, copies[1].ArtifactId);
        AssertEx.Equal(3L, copies[1].Revision.Number);
        AssertEx.Equal(removed.RevisionId, copies[1].Revision.ParentId);
        AssertEx.Equal("first", (await service.ReadArtifactAsync(owner, id, original.RevisionId!.Value, Token)).Content);
        AssertEx.Equal("third", (await service.ReadArtifactAsync(owner, id, receipt.RevisionId!.Value, Token)).Content);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(owner, id, removed.RevisionId.Value, Token));
    }

    [Test]
    public async Task PrivateCopy_SurvivesSessionReplacement_AndReleaseCannotOverwriteOrFollowADeletedReference()
    {
        await using var host = await StartAsync(manual: true, enableReleases: true);
        var services = host.Factory.Services;
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var source = await WorkSessionTestSupport.SeedSessionAsync(services, Guid.NewGuid());
        var first = await SaveAsync(services, source, "first"u8.ToArray());
        var request = Copy("Import", 1, first, "PrivateWorkspace");
        var imported = await service.CommandAsync(owner, id, request, Token);
        var revision = imported.RevisionId!.Value;
        AssertEx.Equal(revision, (await service.CommandAsync(owner, id, request, Token)).RevisionId);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(Guid.NewGuid(), id, revision, Token));

        var session = await WorkSessionTestSupport.ReadSessionAsync(services, source.Id);
        var next = await SaveAsync(services, session, [0, 255, 17], "text/html");
        var reader = scope.ServiceProvider.GetRequiredService<IWorkSessionService>();
        _ = await AssertEx.ThrowsAsync<WorkSessionNotFoundException>(() => reader.GetArtifactAsync(source.Id, first.SourceId, Token));
        AssertEx.Equal("first", (await service.ReadArtifactAsync(owner, id, revision, Token)).Content);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Copy("Import", 2, first, "PrivateWorkspace"), Token));
        var second = await service.CommandAsync(owner, id, Copy("Import", 2, next, "PrivateWorkspace"), Token);
        var detail = await service.GetAsync(owner, id, Token);
        var file = detail.State.Files[^1];
        AssertEx.Equal(revision, file.Revision.ParentId);
        AssertEx.Equal(2, file.Revision.Number);
        var binary = await service.ReadArtifactAsync(owner, id, file.Revision.Id, Token);
        AssertEx.True(binary.IsBase64);
        AssertEx.Equal("application/octet-stream", binary.MediaType);
        AssertEx.Equal("AP8R", binary.Content);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, id, Copy("Release", second.Sequence, next, "PrivateWorkspace", file.Revision.Id, "copy"), Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(owner, id, Copy("Release", second.Sequence, next, "NodeOperators", file.Revision.Id, "output"), Token));
        var release = Copy("Release", second.Sequence, next, "NodeOperators", file.Revision.Id, "copy");
        var receipt = await service.CommandAsync(owner, id, release, Token);
        AssertEx.Equal(receipt.Sequence, (await service.CommandAsync(owner, id, release, Token)).Sequence);
        var exported = (await service.GetAsync(owner, id, Token)).State.Releases.Single();
        AssertEx.Equal(AssertEx.NotNull(file.Revision.ContentHash), exported.ContentHash);
        AssertEx.Equal(2, (await reader.ListArtifactsAsync(source.Id, 0, Token)).Count);

        var delete = RevisionCommand("DeleteRevision", receipt.Sequence, file.Revision.Id);
        _ = await service.CommandAsync(owner, id, delete, Token);
        await using var fresh = services.CreateAsyncScope();
        var reopened = fresh.ServiceProvider.GetRequiredService<SwarmService>();
        await fresh.ServiceProvider.GetRequiredService<SwarmTurns>().RecoverAsync(Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => reopened.ReadArtifactAsync(owner, id, file.Revision.Id, Token));
        AssertEx.Equal("first", (await reopened.ReadArtifactAsync(owner, id, revision, Token)).Content);
        var retained = await fresh.ServiceProvider.GetRequiredService<IWorkSessionService>().ReadArtifactContentAsync(source.Id, exported.ArtifactId, Token);
        AssertEx.True(retained.IsBase64);
        AssertEx.Equal("AP8R", retained.Content);
        AssertEx.Equal("copy", retained.Artifact.Name);
    }

    [Test]
    public async Task Subscription_RechecksTheGrantBeforeCommit_AndClosedReleaseCannotWrite()
    {
        await using var host = await StartAsync(manual: true, enableReleases: false);
        var services = host.Factory.Services;
        await using var scope = services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var session = await WorkSessionTestSupport.SeedSessionAsync(services, Guid.NewGuid());
        var input = await SaveAsync(services, session, Encoding.UTF8.GetBytes("private input"));
        var revision = (await service.CommandAsync(owner, id, Copy("Import", 1, input, "PrivateWorkspace"), Token)).RevisionId!.Value;
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() =>
            service.CommandAsync(owner, id, Copy("Release", 2, input, "NodeOperators", revision, "leak"), Token));
        var member = (await service.GetAsync(owner, id, Token)).State.Participants[0].Id;
        var subscribed = await service.CommandAsync(owner, id, RevisionCommand("Subscribe", 2, revision, member), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", subscribed.Sequence), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var version = await turns.StartAsync(attempt, Token);
        var snapshot = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(snapshot.State.Deliveries.Single().Id, snapshot.State.Tasks[0].DeliveryIds.Single());
        _ = await service.CommandAsync(owner, id, RevisionCommand("Unsubscribe", version, revision, member), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(attempt, Answer("must not publish"), Token));
        var stopped = await service.GetAsync(owner, id, Token);
        AssertEx.False(stopped.State.Subscriptions.Single().Enabled);
        AssertEx.Equal(0L, stopped.State.Subscriptions.Single().AcknowledgedThrough);
        AssertEx.Empty(SwarmTopics.Unread(stopped.State, member, stopped.Version, 0));
        AssertEx.Empty(stopped.State.Releases);
        AssertEx.Equal(1, (await scope.ServiceProvider.GetRequiredService<IAgentWorkSessionStore>().ListArtifactsAsync(session.Id, 0, Token)).Count);
    }

    [Test]
    public async Task PrivateCopy_RestartsAfterSessionDeletionWithOneConsumedDelivery_AndReclaimsOnlyOrphans()
    {
        using var root = new TempDirectory("swarm-kept-files");
        _ = Directory.CreateDirectory(EngineRuntimeTestHost.NodeDataPath(root.Path));
        var owner = Guid.NewGuid();
        Guid id;
        Guid revision;
        Guid sessionId;
        Guid published;
        await using (var host = await StartAsync(manual: true, enableReleases: false, dataRoot: root.Path))
        {
            var services = host.Factory.Services;
            await using var scope = services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
            var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
            var definition = await AddAgentAsync(scope.ServiceProvider);
            id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
            var session = await WorkSessionTestSupport.SeedSessionAsync(services, Guid.NewGuid());
            sessionId = session.Id;
            var input = await SaveAsync(services, session, "original"u8.ToArray());
            revision = (await service.CommandAsync(owner, id, Copy("Import", 1, input, "PrivateWorkspace"), Token)).RevisionId!.Value;
            var member = (await service.GetAsync(owner, id, Token)).State.Participants[0].Id;
            _ = await service.CommandAsync(owner, id, RevisionCommand("Subscribe", 2, revision, member), Token);
            _ = await service.CommandAsync(owner, id, Command("Resume", 3), Token);
            var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(attempt, Token);
            await turns.PublishAsync(attempt, Answer("Derived result"), Token);
            published = (await service.GetAsync(owner, id, Token)).State.Tasks[0].Result!.Id;
            var blobs = scope.ServiceProvider.GetRequiredService<IWorkSessionArtifactBlobStore>();
            var orphan = Guid.NewGuid();
            _ = await blobs.WriteAsync(sessionId, orphan, "uncommitted"u8.ToArray(), Token);
            await scope.ServiceProvider.GetRequiredService<SwarmArtifacts>().RecoverAsync(TimeProvider.System.GetUtcNow().AddDays(1), Token);
            AssertEx.Equal(input.SourceId, blobs.ListStagedIds(sessionId).Single());
            _ = await scope.ServiceProvider.GetRequiredService<IAgentWorkSessionStore>().DeleteAsync(sessionId, Token);
            blobs.DeleteSession(sessionId);
        }

        await using var restarted = await StartAsync(manual: true, enableReleases: false, dataRoot: root.Path);
        await using var next = restarted.Factory.Services.CreateAsyncScope();
        await next.ServiceProvider.GetRequiredService<SwarmTurns>().RecoverAsync(Token);
        var reopened = next.ServiceProvider.GetRequiredService<SwarmService>();
        var detail = await reopened.GetAsync(owner, id, Token);
        AssertEx.Equal("original", (await reopened.ReadArtifactAsync(owner, id, revision, Token)).Content);
        AssertEx.Equal("Derived result", (await reopened.ReadArtifactAsync(owner, id, published, Token)).Content);
        var subscription = detail.State.Subscriptions.Single();
        AssertEx.Equal(3L, subscription.AcknowledgedThrough);
        AssertEx.Empty(SwarmTopics.Unread(detail.State, subscription.RecipientId, detail.Version, 0));
        _ = await reopened.CommandAsync(owner, id, RevisionCommand("DeleteRevision", detail.Version, revision), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => reopened.ReadArtifactAsync(owner, id, published, Token));
        AssertEx.Equal(published, (await reopened.GetAsync(owner, id, Token)).RestrictedRevisions.Single());
    }

    private static SwarmCommand RevisionCommand(string action, long version, Guid revisionId, Guid? recipient = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            Action = action,
            ExpectedVersion = version,
            RevisionId = revisionId,
            ParticipantId = recipient
        };

    private static SwarmCommand Copy(string action, long version, SwarmCopy input, string audience, Guid? revisionId = null, string? name = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            Action = action,
            ExpectedVersion = version,
            Copy = new SwarmCopy
            {
                SessionId = input.SessionId,
                SessionVersion = input.SessionVersion,
                SourceId = revisionId ?? input.SourceId,
                ContentHash = input.ContentHash,
                Audience = audience,
                Name = name
            }
        };

    private static async Task<SwarmCopy> SaveAsync(IServiceProvider services, AgentWorkSessionSnapshot session, byte[] bytes, string mediaType = "text/plain", string name = "output")
    {
        await using var scope = services.CreateAsyncScope();
        var blobs = scope.ServiceProvider.GetRequiredService<IWorkSessionArtifactBlobStore>();
        var store = scope.ServiceProvider.GetRequiredService<IAgentWorkSessionStore>();
        var id = Guid.NewGuid();
        var result = await blobs.WriteAsync(session.Id, id, bytes, Token);
        var saved = await store.AppendArtifactAsync(new AppendWorkSessionArtifactCommand
        {
            SessionId = session.Id,
            ArtifactId = id,
            ExpectedVersion = session.Version,
            OperationId = Guid.NewGuid(),
            Kind = AgentWorkSessionArtifactKind.File,
            Name = name,
            MediaType = mediaType,
            SizeBytes = result.ByteCount,
            ContentSha256 = result.ContentHash,
            ManagedReference = result.OpaqueReference
        }, Token);
        if (saved.SupersededArtifactId is { } replaced)
        {
            blobs.Delete(session.Id, replaced);
        }

        return new SwarmCopy
        {
            SessionId = session.Id,
            SessionVersion = saved.Version,
            SourceId = id,
            ContentHash = result.ContentHash,
            Audience = "PrivateWorkspace"
        };
    }
}
