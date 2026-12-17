namespace XE_Local_AI_Engine.Client.Persistence.Implementation;

using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed partial class SwarmStore
{
    public async Task<IReadOnlyList<SwarmKnowledgePin>> KnowledgePinsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await (from chunk in _db.KnowledgeDocumentChunks.AsNoTracking()
            join document in _db.KnowledgeDocuments.AsNoTracking() on chunk.DocumentId equals document.DocumentId
            where ids.Contains(chunk.ChunkId) && document.Status == "Indexed"
            select new
            {
                chunk.ChunkId,
                chunk.DocumentId,
                chunk.Content,
                chunk.PageNumber,
                chunk.ChunkIndex,
                document.CollectionId,
                document.UpdatedAtUtc,
                document.ContentHash
            }).ToListAsync(cancellationToken);
        return
        [
            .. rows.Select(row => new SwarmKnowledgePin
            {
                ChunkId = row.ChunkId,
                DocumentId = row.DocumentId,
                CollectionId = row.CollectionId,
                UpdatedAtUtc = row.UpdatedAtUtc,
                DocumentDigest = row.ContentHash,
                Page = row.PageNumber,
                Index = row.ChunkIndex,
                Digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Content)))
            })
        ];
    }

    public async Task<HashSet<Guid>> InvalidKnowledgePinsAsync(IReadOnlyList<SwarmKnowledgePin> pins, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pins);
        var current = await KnowledgePinsAsync(pins.Select(item => item.ChunkId).Distinct().ToArray(), cancellationToken);
        return
        [
            .. pins.Where(pin => !current.Any(row => row.ChunkId == pin.ChunkId && row.DocumentId == pin.DocumentId
                                                                                && row.CollectionId == pin.CollectionId && row.UpdatedAtUtc == pin.UpdatedAtUtc &&
                                                                                row.DocumentDigest == pin.DocumentDigest
                                                                                && row.Index == pin.Index && row.Digest == pin.Digest && row.Page == pin.Page)).Select(pin => pin.ChunkId)
        ];
    }

    public async Task<SwarmRecord?> ReadRecordAsync(Guid workspaceId, Guid ownerId, string kind, Guid parentId, long ordinal, CancellationToken cancellationToken)
    {
        var row = await Records(workspaceId, ownerId, kind).SingleOrDefaultAsync(item => item.ParentId == parentId && item.Ordinal == ordinal, cancellationToken);
        return row is null ? null : ToRecord(row);
    }

    public Task<Guid?> RevisionIdAsync(Guid workspaceId, Guid artifactId, long number, CancellationToken cancellationToken) =>
        _db.WorkspaceArtifactRevisions.AsNoTracking()
           .Where(item => item.WorkspaceId == workspaceId && item.ArtifactId == artifactId && item.Number == number)
           .Select(item => (Guid?)item.Id).SingleOrDefaultAsync(cancellationToken);

    public async Task<SwarmRecord?> RoundContainingAsync(Guid workspaceId, Guid ownerId, long sequence, CancellationToken cancellationToken)
    {
        var row = await Records(workspaceId, ownerId, "Round").Where(item => item.Sequence > sequence)
                                                              .OrderBy(item => item.Sequence).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : ToRecord(row);
    }

    public async Task<bool> IsDeletedAsync(Guid workspaceId, Guid id, CancellationToken cancellationToken)
    {
        var deletion = await _db.SwarmEvents.AsNoTracking().FirstOrDefaultAsync(row =>
            row.WorkspaceId == workspaceId && row.Kind == "DeleteRevision" && row.RevisionId == id, cancellationToken);
        return deletion is not null;
    }

    private IQueryable<SwarmArchiveEntry> Records(Guid workspaceId, Guid ownerId, string kind) =>
        _db.SwarmArchive.AsNoTracking().Where(item => item.WorkspaceId == workspaceId && item.OwnerId == ownerId && item.Kind == kind);

    private static SwarmRecord ToRecord(SwarmArchiveEntry row) =>
        new()
        {
            Id = row.Id,
            Kind = row.Kind,
            ParentId = row.ParentId,
            Ordinal = row.Ordinal,
            Payload = row.Payload
        };
}
