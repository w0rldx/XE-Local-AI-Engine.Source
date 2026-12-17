namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed partial class SwarmStore
{
    public const int MaxActiveWorkspaces = 8;
    private readonly NodeChatDbContext _db;
    private readonly TimeProvider _clock;

    public SwarmStore(NodeChatDbContext db, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        _db = db;
        _clock = clock;
    }

    public async Task<SwarmSnapshot?> ReadAsync(Guid workspaceId, Guid? ownerId, CancellationToken cancellationToken)
    {
        var workspace = await _db.SwarmWorkspaces.AsNoTracking()
                                 .SingleOrDefaultAsync(row => row.Id == workspaceId && (!ownerId.HasValue || row.OwnerId == ownerId), cancellationToken);
        return workspace is null ? null : Snapshot(workspace);
    }

    // SQLite needs equality on the leading index column to return active workspaces in ready order.
    private IQueryable<SwarmWorkspace> Active => _db.SwarmWorkspaces.Where(row => row.IsActive == EF.Parameter(true));

    public async Task<IReadOnlyList<SwarmSnapshot>> ActiveWorkspacesAsync(CancellationToken cancellationToken)
    {
        // A damaged row must neither stop the node from booting nor be dispatched or rewritten.
        var query = Active.OrderBy(row => row.UpdatedAtUtc).ThenBy(row => row.Id).Take(MaxActiveWorkspaces);
        var rows = await _db.ListSkippingUnreadableAsync(query, cancellationToken);
        return [.. rows.Select(Snapshot)];
    }

    public async Task<IReadOnlyList<SwarmSnapshot>> ListAsync(Guid ownerId, int offset, CancellationToken cancellationToken)
    {
        var page = _db.SwarmWorkspaces.Where(row => row.OwnerId == ownerId)
                      .OrderByDescending(row => row.UpdatedAtUtc).ThenBy(row => row.Id).Skip(offset).Take(20);
        var rows = await _db.ListSkippingUnreadableAsync(page, cancellationToken);
        return rows.ConvertAll(Snapshot);
    }

    public async Task<IReadOnlyList<SwarmJournalEntry>> EventsAsync(Guid workspaceId, long after, CancellationToken cancellationToken)
    {
        var rows = await _db.SwarmEvents.AsNoTracking().Where(row => row.WorkspaceId == workspaceId && row.Sequence > after)
                            .OrderBy(row => row.Sequence).Take(64).ToListAsync(cancellationToken);
        return rows.ConvertAll(static row => Entry(row));
    }

    public async Task<SwarmJournalEntry?> FindOperationAsync(Guid? workspaceId, Guid operationId, ReadOnlyMemory<byte> requestHash, CancellationToken cancellationToken)
    {
        var recorded = await _db.SwarmEvents.AsNoTracking().SingleOrDefaultAsync(row => row.Id == operationId, cancellationToken);
        if (recorded is null)
        {
            return null;
        }

        if ((workspaceId.HasValue ? recorded.WorkspaceId != workspaceId : recorded.Sequence != 1)
            || !CryptographicOperations.FixedTimeEquals(recorded.RequestHash, requestHash.Span))
        {
            throw new SwarmConflictException("This operation id was already used for a different request.");
        }

        return Entry(recorded, replayed: true);
    }

    public async Task<IReadOnlyList<Guid>> UnreferencedAsync(IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var known = await _db.WorkspaceArtifactRevisions.AsNoTracking().Where(row => candidates.Contains(row.Id))
                             .Select(row => row.Id).ToArrayAsync(cancellationToken);
        // Materialize the authenticated event before treating a committed revision as a tombstone.
        var deleted = await _db.ListSkippingUnreadableAsync(_db.SwarmEvents.Where(row => row.Kind == "DeleteRevision" && row.RevisionId.HasValue
                                                                                                                      && candidates.Contains(row.RevisionId.Value)), cancellationToken);
        var released = deleted.Select(row => row.RevisionId!.Value).ToHashSet();
        return [.. candidates.Where(id => !known.Contains(id) || released.Contains(id))];
    }

    public async Task<IReadOnlyList<Guid>> UnreferencedCopiesAsync(Guid sessionId, IReadOnlyCollection<Guid> candidates, CancellationToken cancellationToken)
    {
        var known = await _db.AgentWorkSessionArtifacts.AsNoTracking().Where(row => row.SessionId == sessionId && candidates.Contains(row.Id))
                             .Select(row => row.Id).ToArrayAsync(cancellationToken);
        return [.. candidates.Except(known)];
    }

    public async Task<SwarmPublication?> ReadRevisionAsync(Guid workspaceId, Guid revisionId, CancellationToken cancellationToken)
    {
        var row = await _db.WorkspaceArtifactRevisions.AsNoTracking()
                           .SingleOrDefaultAsync(value => value.WorkspaceId == workspaceId && value.Id == revisionId, cancellationToken);
        return Publication(row);
    }

    public async Task<SwarmPublication?> ReadHeadAsync(Guid workspaceId, Guid artifactId, CancellationToken cancellationToken) =>
        Publication(await LatestAsync(workspaceId, artifactId, cancellationToken));

    private Task<WorkspaceArtifactRevision?> LatestAsync(Guid workspaceId, Guid artifactId, CancellationToken cancellationToken) =>
        _db.WorkspaceArtifactRevisions.AsNoTracking().Where(row => row.WorkspaceId == workspaceId && row.ArtifactId == artifactId)
           .OrderByDescending(row => row.Number).FirstOrDefaultAsync(cancellationToken);

    private static SwarmPublication? Publication(WorkspaceArtifactRevision? row) =>
        row is null
            ? null
            : new SwarmPublication
            {
                RevisionId = row.Id,
                ArtifactId = row.ArtifactId,
                Number = row.Number,
                ParentId = row.ParentId,
                AuthorId = row.AuthorId,
                TaskId = row.TaskId,
                SizeBytes = row.SizeBytes,
                ContentHash = Convert.ToHexString(row.ContentHash),
                OperationId = row.OperationId,
                Sequence = row.Sequence
            };

    private async Task CheckDefinitionsAsync(IReadOnlyCollection<KeyValuePair<Guid, int>> definitions, CancellationToken cancellationToken)
    {
        if (definitions.Count != 0)
        {
            var ids = definitions.Select(pair => pair.Key).ToArray();
            var current = await _db.AgentDefinitions.AsNoTracking().Where(row => ids.Contains(row.Id))
                                   .Select(row => new
                                   {
                                       row.Id,
                                       row.Version
                                   }).ToDictionaryAsync(row => row.Id, row => row.Version, cancellationToken);
            if (definitions.Any(pair => !current.TryGetValue(pair.Key, out var version) || version != pair.Value))
            {
                throw new SwarmConflictException("A saved participant changed during this operation.");
            }
        }
    }

    public async Task<SwarmJournalEntry> CommitAsync(SwarmChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        // The SQLite write transaction serializes the version, grants, mailbox and head checks with the journal insert.
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var existing = await FindOperationAsync(change.ExpectedVersion == 0 ? null : change.WorkspaceId, change.OperationId, change.RequestHash, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var workspace = await _db.SwarmWorkspaces.AsNoTracking().SingleOrDefaultAsync(row => row.Id == change.WorkspaceId, cancellationToken);
        if (change.OwnerId == Guid.Empty || (workspace?.Version ?? 0) != change.ExpectedVersion || (workspace is not null && workspace.OwnerId != change.OwnerId))
        {
            throw new SwarmConflictException("The workspace has changed. Refresh before retrying.");
        }

        if (change.IsActive && workspace?.IsActive != true
                            && await Active.CountAsync(cancellationToken) >= MaxActiveWorkspaces)
        {
            throw new SwarmConflictException("The node has reached its limit of active workspaces. Pause a group or try again later.");
        }

        if (change.KnowledgePins.Count > 0 && (await InvalidKnowledgePinsAsync(change.KnowledgePins, cancellationToken)).Count > 0)
        {
            throw new SwarmConflictException("The selected Knowledge material changed.");
        }

        await CheckDefinitionsAsync(change.DefinitionVersions, cancellationToken);
        if (change.TemplateId is { } templateId)
        {
            _ = await CurrentTemplateAsync(change.OwnerId, templateId, change.TemplateVersion, cancellationToken);
        }

        var revision = change.Publication is null ? null : await PrepareRevisionAsync(change, change.Publication, cancellationToken);
        if (change.RevisionId.HasValue && !await _db.WorkspaceArtifactRevisions.AsNoTracking()
                                                    .AnyAsync(row => row.WorkspaceId == change.WorkspaceId && row.Id == change.RevisionId, cancellationToken))
        {
            throw new SwarmConflictException("The selected revision no longer exists in this workspace.");
        }

        if (change.Transfer is { } transfer)
        {
            await PrepareTransferAsync(change, transfer, cancellationToken);
        }

        if (workspace is null)
        {
            workspace = new SwarmWorkspace
            {
                Id = change.WorkspaceId,
                OwnerId = change.OwnerId
            };
            _db.SwarmWorkspaces.Add(workspace);
        }
        else
        {
            // Version is authenticated even when two transitions have byte-identical snapshots.
            _db.SwarmWorkspaces.Attach(workspace).Property(row => row.StateJson).IsModified = true;
        }

        workspace.StateJson = change.StateJson.ToArray();
        workspace.IsActive = change.IsActive;
        workspace.Version = checked(workspace.Version + 1);
        workspace.UpdatedAtUtc = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var journal = new SwarmEvent
        {
            Id = change.OperationId,
            WorkspaceId = workspace.Id,
            Sequence = workspace.Version,
            OccurredAtUtc = workspace.UpdatedAtUtc,
            Kind = change.Kind,
            ParticipantId = change.ParticipantId,
            TaskId = change.TaskId,
            AttemptId = change.AttemptId,
            InvocationId = change.InvocationId,
            RevisionId = revision?.Id ?? change.RevisionId,
            RequestHash = change.RequestHash.ToArray()
        };
        var records = change.Records.Select(item => new SwarmArchiveEntry
        {
            Id = item.Id,
            WorkspaceId = workspace.Id,
            OwnerId = workspace.OwnerId,
            Kind = item.Kind,
            ParentId = item.ParentId,
            Ordinal = item.Ordinal,
            Sequence = workspace.Version,
            Payload = item.Payload.ToArray()
        }).ToArray();
        _db.SwarmArchive.AddRange(records);
        _db.SwarmEvents.Add(journal);
        if (revision is not null)
        {
            _db.WorkspaceArtifactRevisions.Add(revision);
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Entry(journal);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new SwarmConflictException("Another writer changed this workspace.", exception);
        }
        finally
        {
            _db.Entry(workspace).State = EntityState.Detached;
            _db.Entry(journal).State = EntityState.Detached;
            foreach (var record in records)
            {
                _db.Entry(record).State = EntityState.Detached;
            }

            if (revision is not null)
            {
                _db.Entry(revision).State = EntityState.Detached;
            }
        }
    }

    private async Task PrepareTransferAsync(SwarmChange change, WorkspaceTransfer transfer, CancellationToken cancellationToken)
    {
        if (change.Kind == "Import" && transfer.Source is { } source && transfer.Destination is null && change.Publication is { } copy
            && copy.SizeBytes == source.SizeBytes && string.Equals(copy.ContentHash, source.ContentSha256, StringComparison.OrdinalIgnoreCase))
        {
            var current = await _db.AgentWorkSessionArtifacts.AsNoTracking()
                                   .SingleOrDefaultAsync(row => row.Id == source.Id && row.SessionId == source.SessionId && row.IsValid, cancellationToken);
            if (current is null || current.SizeBytes != source.SizeBytes || current.ContentSha256 != source.ContentSha256
                || current.MediaType != source.MediaType || current.Name != source.Name || current.Sequence != source.Sequence
                || !await _db.AgentWorkSessions.AsNoTracking().AnyAsync(row =>
                    row.Id == source.SessionId && row.Version == transfer.SessionVersion, cancellationToken))
            {
                throw new SwarmConflictException("The source changed. Select the current session artifact again.");
            }

            return;
        }

        if (change.Kind == "Release" && transfer.Destination is { } destination && transfer.Source is null
            && transfer.SessionVersion == destination.ExpectedVersion && change.RevisionId is { } revisionId
            && await ReadRevisionAsync(change.WorkspaceId, revisionId, cancellationToken) is { } revision
            && revision.ContentHash == destination.ContentSha256 && revision.SizeBytes == destination.SizeBytes)
        {
            var sessions = new AgentWorkSessionStore(_db, _clock);
            transfer.CommittedSequence = await sessions.StageReleaseAsync(destination, cancellationToken);
            return;
        }

        throw new SwarmConflictException("The selected copy no longer matches its source.");
    }

    private async Task<WorkspaceArtifactRevision> PrepareRevisionAsync(SwarmChange change, SwarmPublication revision, CancellationToken cancellationToken)
    {
        var head = await LatestAsync(change.WorkspaceId, revision.ArtifactId, cancellationToken);
        if (revision.ParentId != head?.Id || revision.Number != checked((head?.Number ?? 0) + 1)
                                          || revision.AuthorId != (change.Transfer?.Source is null ? change.ParticipantId : change.OwnerId)
                                          || revision.TaskId != (change.Transfer?.Source is null ? change.TaskId : change.OperationId)
                                          || await _db.WorkspaceArtifactRevisions.AnyAsync(row => row.WorkspaceId == change.WorkspaceId && row.TaskId == revision.TaskId, cancellationToken))
        {
            throw new SwarmConflictException("The task or artifact head no longer matches this publication.");
        }

        return new WorkspaceArtifactRevision
        {
            Id = revision.RevisionId,
            WorkspaceId = change.WorkspaceId,
            ArtifactId = revision.ArtifactId,
            Number = revision.Number,
            ParentId = revision.ParentId,
            AuthorId = revision.AuthorId,
            TaskId = revision.TaskId,
            OperationId = change.OperationId,
            Sequence = change.ExpectedVersion + 1,
            SizeBytes = revision.SizeBytes,
            ContentHash = Convert.FromHexString(revision.ContentHash)
        };
    }

    private static SwarmSnapshot Snapshot(SwarmWorkspace workspace) =>
        new()
        {
            WorkspaceId = workspace.Id,
            OwnerId = workspace.OwnerId,
            Version = workspace.Version,
            UpdatedAtUtc = workspace.UpdatedAtUtc,
            StateJson = workspace.StateJson
        };

    private static SwarmJournalEntry Entry(SwarmEvent row, bool replayed = false) =>
        new()
        {
            Replayed = replayed,
            WorkspaceId = row.WorkspaceId,
            Sequence = row.Sequence,
            OperationId = row.Id,
            Kind = row.Kind,
            OccurredAtUtc = row.OccurredAtUtc,
            ParticipantId = row.ParticipantId,
            TaskId = row.TaskId,
            AttemptId = row.AttemptId,
            InvocationId = row.InvocationId,
            RevisionId = row.RevisionId
        };
}
