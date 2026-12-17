namespace XE_Local_AI_Engine.Client.Persistence.Tests.Swarms;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Client.Persistence.Tests.WorkSessions;

[Category(TestCategories.Integration)]
public sealed class SwarmStoreTests
{
    private static readonly CancellationToken Token = CancellationToken.None;

    [Test]
    public async Task Migration_AddsOnlyNewTablesAndEnforcesOwnershipAndSequence()
    {
        const string previous = "20261202131315_AddBenchmarkProjectRunSetRevision";
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("swarm.sqlite", previous);
        AssertEx.False(await probe.TableExistsAsync("swarm_workspaces"));
        await probe.MigrateToAsync("20261215192545_AddSwarmWorkspaces");
        AssertEx.True(await probe.IndexExistsAsync("swarm_workspaces", "ux_swarm_workspaces_active", unique: true, "is_active"));
        AssertEx.True(await probe.IndexExistsAsync("swarm_events", "ux_swarm_events_sequence", unique: true, "workspace_id", "sequence"));
        AssertEx.True(await probe.IndexExistsAsync("workspace_artifact_revisions", "ux_workspace_artifact_revisions_number", unique: true, "workspace_id", "artifact_id", "number"));
        AssertEx.True(await probe.IndexExistsAsync("workspace_artifact_revisions", "ux_workspace_artifact_revisions_task", unique: true, "workspace_id", "task_id"));
        AssertEx.True(await probe.ForeignKeyExistsAsync("workspace_artifact_revisions", "workspace_id", "swarm_workspaces"));
        AssertEx.True(await probe.ForeignKeyExistsAsync("swarm_events", "workspace_id", "swarm_workspaces"));
        await probe.MigrateToAsync(previous);
        AssertEx.False(await probe.TableExistsAsync("swarm_workspaces"));
        AssertEx.True(await probe.TableExistsAsync("agent_work_session_artifacts"));
    }

    [Test]
    public async Task Migration_KeepsEncryptedStateAndRefusesAnUnsafeDowngrade()
    {
        const string previous = "20261215192545_AddSwarmWorkspaces";
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        await using var db = fixture.CreateContext();
        var migrator = db.Database.GetService<IMigrator>();
        await migrator.MigrateAsync(previous, Token);
        var store = new SwarmStore(db, TimeProvider.System);
        var original = Change(Guid.NewGuid(), 0);
        _ = await store.CommitAsync(original, Token);
        await migrator.MigrateAsync(null, Token);
        var other = Guid.NewGuid();
        _ = await store.CommitAsync(Change(other, 0), Token);
        var blocked = await AssertEx.ThrowsAsync<SqliteException>(() => migrator.MigrateAsync(previous, Token));
        AssertEx.Equal(19, blocked.SqliteErrorCode);
        AssertEx.Equal(2, (await store.ActiveWorkspacesAsync(Token)).Count);
        _ = await store.CommitAsync(Change(other, 1, active: false), Token);
        await migrator.MigrateAsync(previous, Token);
        var restored = (await store.ActiveWorkspacesAsync(Token)).Single();
        AssertEx.Equal(original.WorkspaceId, restored.WorkspaceId);
        AssertEx.True(original.StateJson.Span.SequenceEqual(restored.StateJson.Span));
        AssertEx.Equal(2, (await store.EventsAsync(other, 0, Token)).Count);
    }

    [Test]
    public async Task Continuity_UpgradesOldState_AndAuthenticatesArchivedRounds()
    {
        const string previous = "20261216010037_AllowConcurrentSwarmWorkspaces";
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        await using var db = fixture.CreateContext();
        var migrator = db.Database.GetService<IMigrator>();
        await migrator.MigrateAsync(previous, Token);
        var store = new SwarmStore(db, TimeProvider.System);
        var id = Guid.NewGuid();
        var old = Change(id, 0);
        _ = await store.CommitAsync(old, Token);
        await migrator.MigrateAsync("20261216163939_AddSwarmContinuity", Token);
        var restored = AssertEx.NotNull(await store.ReadAsync(id, id, Token));
        AssertEx.True(old.StateJson.Span.SequenceEqual(restored.StateJson.Span));

        var record = new SwarmRecord
        {
            Id = Guid.NewGuid(),
            Kind = "Round",
            ParentId = id,
            Ordinal = 1,
            Payload = "sealed draft"u8.ToArray()
        };
        var change = Change(id, 1, records: [record]);
        _ = await store.CommitAsync(change, Token);
        AssertEx.True((await store.CommitAsync(change, Token)).Replayed);
        var current = AssertEx.NotNull(await store.RoundContainingAsync(id, id, 1, Token));
        AssertEx.True(current.Payload.Span.SequenceEqual(record.Payload.Span));
        AssertEx.Null(await store.ReadRecordAsync(id, Guid.NewGuid(), "Round", id, 1, Token));
        AssertEx.Null(await store.RoundContainingAsync(Guid.NewGuid(), id, 1, Token));
        _ = await AssertEx.ThrowsAsync<SqliteException>(() => migrator.MigrateAsync(previous, Token));
        await fixture.RawExecuteAsync("UPDATE swarm_archive SET ordinal = 2");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => store.ReadRecordAsync(id, id, "Round", id, 2, Token));
    }

    [Test]
    public async Task Publication_CrossesTheLegacyNumberBoundary_AndCannotBeDowngraded()
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        var id = Guid.NewGuid();
        await using var db = fixture.CreateContext();
        var store = new SwarmStore(db, TimeProvider.System);
        var initial = Change(id, 0);
        _ = await store.CommitAsync(initial, Token);
        var head = new WorkspaceArtifactRevision
        {
            Id = Guid.NewGuid(),
            WorkspaceId = id,
            ArtifactId = Guid.NewGuid(),
            Number = int.MaxValue,
            AuthorId = Guid.NewGuid(),
            TaskId = Guid.NewGuid(),
            OperationId = initial.OperationId,
            Sequence = 1,
            SizeBytes = 5,
            ContentHash = SHA256.HashData("draft"u8)
        };
        _ = db.WorkspaceArtifactRevisions.Add(head);
        _ = await db.SaveChangesAsync(Token);

        const long next = (long)int.MaxValue + 1;
        var revision = Revision(head.ArtifactId, parentId: head.Id, number: next);
        _ = await store.CommitAsync(Change(id, 1, revision), Token);
        AssertEx.Equal(next, AssertEx.NotNull(await store.ReadRevisionAsync(id, revision.RevisionId, Token)).Number);
        AssertEx.Equal(revision.RevisionId, await store.RevisionIdAsync(id, head.ArtifactId, next, Token));
        var migrator = db.Database.GetService<IMigrator>();
        _ = await AssertEx.ThrowsAsync<SqliteException>(() => migrator.MigrateAsync("20261216010037_AllowConcurrentSwarmWorkspaces", Token));
        AssertEx.Equal(head.Id, AssertEx.NotNull(await store.ReadRevisionAsync(id, revision.RevisionId, Token)).ParentId);
    }

    [Test]
    [Arguments("Source")]
    [Arguments("Memory")]
    [Arguments("Analysis")]
    public async Task PrivateRecords_AuthenticateTheirPurposeAndCheckpoint(string kind)
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        await using var db = fixture.CreateContext();
        var store = new SwarmStore(db, TimeProvider.System);
        var id = Guid.NewGuid();
        var record = new SwarmRecord
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            ParentId = Guid.NewGuid(),
            Ordinal = 1,
            Payload = "private inputs"u8.ToArray()
        };
        _ = await store.CommitAsync(Change(id, 0, records: [record]), Token);
        AssertEx.Null(await store.ReadRecordAsync(id, Guid.NewGuid(), kind, record.ParentId, 1, Token));
        var saved = AssertEx.NotNull(await store.ReadRecordAsync(id, id, kind, record.ParentId, 1, Token));
        AssertEx.True(saved.Payload.Span.SequenceEqual(record.Payload.Span));
        await fixture.RawExecuteAsync("UPDATE swarm_archive SET sequence = sequence + 1");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => store.ReadRecordAsync(id, id, kind, record.ParentId, 1, Token));
        await fixture.RawExecuteAsync("UPDATE swarm_archive SET sequence = sequence - 1, kind = 'Round'");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => store.ReadRecordAsync(id, id, "Round", record.ParentId, 1, Token));
    }

    [Test]
    public async Task Recovery_RequiresAnAuthenticatedTombstoneToDiscardCommittedBytes()
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        await using var db = fixture.CreateContext();
        var store = new SwarmStore(db, TimeProvider.System);
        var id = Guid.NewGuid();
        var revision = Revision();
        _ = await store.CommitAsync(Change(id, 0), Token);
        _ = await store.CommitAsync(Change(id, 1, revision), Token);
        _ = await store.CommitAsync(Change(id, 2, deleted: revision.RevisionId), Token);
        AssertEx.True(await store.IsDeletedAsync(id, revision.RevisionId, Token));
        AssertEx.Equal(revision.RevisionId, (await store.UnreferencedAsync([revision.RevisionId], Token)).Single());
        await fixture.RawExecuteAsync("UPDATE swarm_events SET occurred_at_utc = 0 WHERE kind = 'DeleteRevision'");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => store.IsDeletedAsync(id, revision.RevisionId, Token));
        var orphan = Guid.NewGuid();
        AssertEx.Equal(orphan, (await store.UnreferencedAsync([revision.RevisionId, orphan], Token)).Single());
    }

    [Test]
    public async Task TemplatesAndFacts_AuthenticateOwnersVersionsAndIdenticalResaves()
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        var owner = Guid.NewGuid();
        var original = "personal role"u8.ToArray();
        await using var db = fixture.CreateContext();
        var store = new SwarmStore(db, TimeProvider.System);
        var saved = AssertEx.NotNull(await store.ChangeTemplateAsync(owner, null, 0, original, [], Token));
        var stored = AssertEx.NotNull(await fixture.RawScalarAsync("SELECT setup_json FROM swarm_templates") as byte[]);
        AssertEx.True(stored.AsSpan().IndexOf(original) < 0);
        var resaved = AssertEx.NotNull(await store.ChangeTemplateAsync(owner, saved.Id, saved.Version, original, [], Token));
        AssertEx.Equal(2L, resaved.Version);
        AssertEx.True((await store.TemplatesAsync(owner, 0, Token)).Single().SetupJson.Span.SequenceEqual(original));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => store.ChangeTemplateAsync(owner, saved.Id, 1, null, [], Token));
        await fixture.RawExecuteAsync("UPDATE swarm_templates SET version = 3");
        AssertEx.Equal(0, (await store.TemplatesAsync(owner, 0, Token)).Count);
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => store.ChangeTemplateAsync(owner, saved.Id, 3, null, [], Token));
        var fact = new SwarmRecord
        {
            Id = Guid.NewGuid(),
            Kind = "Fact",
            ParentId = Guid.NewGuid(),
            Ordinal = 1,
            Payload = "sealed value"u8.ToArray()
        };
        _ = await store.CommitAsync(Change(owner, 0, records: [fact]), Token);
        await fixture.RawExecuteAsync("UPDATE swarm_archive SET ordinal = 2 WHERE kind = 'Fact'");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => store.ReadRecordAsync(owner, owner, "Fact", fact.ParentId, 2, Token));
    }

    [Test]
    public async Task SimultaneousAdmission_EnforcesTheLimitWithoutBlockingAnExistingWorkspace()
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        await using var db = fixture.CreateContext();
        var store = new SwarmStore(db, TimeProvider.System);
        for (var index = 0; index < SwarmStore.MaxActiveWorkspaces - 1; index++)
        {
            _ = await store.CommitAsync(Change(Guid.NewGuid(), 0), Token);
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidates = new[]
        {
            Guid.NewGuid(),
            Guid.NewGuid()
        };
        var writers = candidates.Select(AdmitAsync).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(30), Token);
        var admitted = results.Single(result => result is not null)!;
        var waiting = candidates.Single(id => id != admitted.WorkspaceId);
        AssertEx.Equal(SwarmStore.MaxActiveWorkspaces, (await store.ActiveWorkspacesAsync(Token)).Count);
        AssertEx.Null(await store.ReadAsync(waiting, waiting, Token));
        _ = await store.CommitAsync(Change(admitted.WorkspaceId, 1), Token);
        _ = await store.CommitAsync(Change(admitted.WorkspaceId, 2, active: false), Token);
        _ = await store.CommitAsync(Change(waiting, 0), Token);
        AssertEx.Equal(SwarmStore.MaxActiveWorkspaces, (await store.ActiveWorkspacesAsync(Token)).Count);

        async Task<SwarmJournalEntry?> AdmitAsync(Guid id)
        {
            await using var context = fixture.CreateContext();
            await start.Task;
            try
            {
                return await new SwarmStore(context, TimeProvider.System).CommitAsync(Change(id, 0), Token);
            }
            catch (SwarmConflictException)
            {
                return null;
            }
        }
    }

    [Test]
    public async Task Commit_ReplaySurvivesReopen_AndRejectsAnotherPayloadOrWorkspace()
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        var id = Guid.NewGuid();
        var creation = Change(id, 0);
        var draft = Revision();
        var publish = Change(id, 1, draft);
        await using (var context = fixture.CreateContext())
        {
            var store = new SwarmStore(context, TimeProvider.System);
            _ = await store.CommitAsync(creation, Token);
            AssertEx.False((await store.CommitAsync(publish, Token)).Replayed);
            _ = await store.CommitAsync(Change(id, 2), Token);
        }

        var file = await SqliteFileProbe.ReadAllBytesAsync(fixture.DatabasePath);
        AssertEx.True(file.AsSpan().IndexOf("ArtifactPublished"u8) >= 0);
        AssertEx.True(file.AsSpan().IndexOf(creation.StateJson.Span) < 0);
        AssertEx.True(file.AsSpan().IndexOf(publish.RequestHash.Span) < 0);
        AssertEx.True(file.AsSpan().IndexOf(Convert.FromHexString(draft.ContentHash)) < 0);

        await using var reader = fixture.CreateContext();
        var reopened = new SwarmStore(reader, TimeProvider.System);
        AssertEx.Empty(await reopened.ListAsync(Guid.NewGuid(), 0, Token));
        AssertEx.Equal(id, (await reopened.ListAsync(id, 0, Token)).Single().OwnerId);
        var snapshot = AssertEx.NotNull(await reopened.ReadAsync(id, id, Token));
        AssertEx.Equal(3L, snapshot.Version);
        AssertEx.True(snapshot.StateJson.Span.SequenceEqual(creation.StateJson.Span));
        var replay = await reopened.CommitAsync(publish, Token);
        AssertEx.True(replay.Replayed);
        AssertEx.Equal(2L, replay.Sequence);
        AssertEx.Equal(draft.RevisionId, replay.RevisionId);
        AssertEx.Equal(draft.ContentHash, AssertEx.NotNull(await reopened.ReadRevisionAsync(id, draft.RevisionId, Token)).ContentHash);
        AssertEx.Null(await reopened.ReadRevisionAsync(Guid.NewGuid(), draft.RevisionId, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => reopened.FindOperationAsync(Guid.NewGuid(), publish.OperationId, publish.RequestHash, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => reopened.FindOperationAsync(id, publish.OperationId, creation.RequestHash, Token));
        AssertEx.Equal(1, (await reopened.EventsAsync(id, 2, Token)).Count);
        AssertEx.Empty(await reopened.EventsAsync(Guid.NewGuid(), 0, Token));

        // A forged event must never authorize cleanup of a committed file.
        await fixture.RawExecuteAsync("UPDATE swarm_events SET kind = 'DeleteRevision' WHERE sequence = 2");
        var orphan = Guid.NewGuid();
        AssertEx.Equal(orphan, (await reopened.UnreferencedAsync([orphan, draft.RevisionId], Token)).Single());
        await fixture.RawExecuteAsync("UPDATE workspace_artifact_revisions SET number = 42");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => reopened.ReadRevisionAsync(id, draft.RevisionId, Token));
        await fixture.RawExecuteAsync("UPDATE swarm_workspaces SET version = 42");
        _ = await AssertEx.ThrowsAsync<CryptographicException>(() => reopened.ReadAsync(id, id, Token));
        AssertEx.Null(await reopened.ReadAsync(id, Guid.NewGuid(), Token));
        AssertEx.Empty(await reopened.ActiveWorkspacesAsync(Token));
        AssertEx.Empty(await reopened.ListAsync(id, 0, Token));
        var healthy = Guid.NewGuid();
        _ = await reopened.CommitAsync(Change(healthy, 0), Token);
        AssertEx.Equal(healthy, (await reopened.ActiveWorkspacesAsync(Token)).Single().WorkspaceId);
    }

    [Test]
    public async Task ConcurrentPublication_OneWriterOwnsTheHeadAndSequence()
    {
        using var fixture = new WorkSessionTestFixture();
        await MigratedDatabaseTemplate.CopyChatHeadAsync(fixture.DatabasePath);
        var id = Guid.NewGuid();
        await using var context = fixture.CreateContext();
        var store = new SwarmStore(context, TimeProvider.System);
        _ = await store.CommitAsync(Change(id, 0), Token);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Revision();
        var second = Revision(first.ArtifactId, first.TaskId);
        var writers = new[]
        {
            PublishAsync(first),
            PublishAsync(second)
        };
        start.SetResult();
        var results = await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(30), Token);
        var winner = results.Single(result => result is not null)!;
        AssertEx.Equal(2L, winner.Sequence);
        AssertEx.Equal(2, (await store.EventsAsync(id, 0, Token)).Count);
        AssertEx.Equal(1, await context.WorkspaceArtifactRevisions.CountAsync(Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => store.CommitAsync(Change(id, 2, Revision(first.ArtifactId)), Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => store.CommitAsync(Change(id, 2, Revision(first.ArtifactId, first.TaskId, winner.RevisionId)), Token));
        var revised = Revision(first.ArtifactId, parentId: winner.RevisionId);
        _ = await store.CommitAsync(Change(id, 2, revised, active: false), Token);
        AssertEx.Empty(await store.ActiveWorkspacesAsync(Token));
        AssertEx.Equal(winner.RevisionId, AssertEx.NotNull(await store.ReadRevisionAsync(id, revised.RevisionId, Token)).ParentId);
        AssertEx.Equal(3L, AssertEx.NotNull(await store.ReadAsync(id, id, Token)).Version);

        async Task<SwarmJournalEntry?> PublishAsync(SwarmPublication revision)
        {
            await using var db = fixture.CreateContext();
            await start.Task;
            try
            {
                return await new SwarmStore(db, TimeProvider.System).CommitAsync(Change(id, 1, revision), Token);
            }
            catch (SwarmConflictException)
            {
                return null;
            }
        }
    }

    private static SwarmChange Change(Guid workspaceId, long expected, SwarmPublication? revision = null, bool active = true, IReadOnlyList<SwarmRecord>? records = null, Guid? deleted = null) =>
        new()
        {
            WorkspaceId = workspaceId,
            OwnerId = workspaceId,
            ExpectedVersion = expected,
            OperationId = Guid.NewGuid(),
            RequestHash = RandomNumberGenerator.GetBytes(32),
            StateJson = Encoding.UTF8.GetBytes("private mailbox " + workspaceId.ToString("N")),
            Kind = (deleted, revision) switch
            {
                (not null, _) => "DeleteRevision",
                (_, not null) => "ArtifactPublished",
                _ => "Transition"
            },
            RevisionId = deleted,
            ParticipantId = revision?.AuthorId,
            TaskId = revision?.TaskId,
            IsActive = active,
            Publication = revision,
            Records = records ?? []
        };

    private static SwarmPublication Revision(Guid? artifactId = null, Guid? taskId = null, Guid? parentId = null, long? number = null) =>
        new()
        {
            RevisionId = Guid.NewGuid(),
            ArtifactId = artifactId ?? Guid.NewGuid(),
            ParentId = parentId,
            Number = number ?? (parentId.HasValue ? 2 : 1),
            AuthorId = Guid.NewGuid(),
            TaskId = taskId ?? Guid.NewGuid(),
            ContentHash = Convert.ToHexString(SHA256.HashData("draft"u8)),
            SizeBytes = 5
        };
}
