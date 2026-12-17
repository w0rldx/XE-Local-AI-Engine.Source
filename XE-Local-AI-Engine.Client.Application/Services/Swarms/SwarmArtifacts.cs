namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Blobs;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.WorkSessions;
using XE_Local_AI_Engine.Providers.Abstractions;

public sealed partial class SwarmArtifacts
{
    internal const int MaxBytes = 16 * 1024;
    internal const int MaxFileBytes = 1024 * 1024;
    private const string PlainText = "text/plain; charset=utf-8";
    private const string Download = "application/octet-stream";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly ManagedEncryptedBlobStore _blobs;
    private readonly SwarmStore _store;
    private readonly IAgentWorkSessionStore _sessions;
    private readonly IWorkSessionArtifactBlobStore _sessionBlobs;
    private readonly IWorkSessionEventPublisher _publisher;
    private readonly WorkSessionOptions _options;
    private readonly INodeRuntimeSettings _settings;
    private readonly SwarmPrivileges _privileges;

    public SwarmArtifacts(INodeDataDirectory directory, INodeSqliteKeyHolder keys, SwarmStore store,
        IAgentWorkSessionStore sessions, IWorkSessionArtifactBlobStore sessionBlobs, IWorkSessionEventPublisher publisher,
        IOptions<WorkSessionOptions> options, SwarmPrivileges privileges, INodeRuntimeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(sessionBlobs);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(privileges);
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _store = store;
        _sessions = sessions;
        _sessionBlobs = sessionBlobs;
        _publisher = publisher;
        _options = options.Value;
        _privileges = privileges;
        _blobs = new ManagedEncryptedBlobStore(directory, keys, "swarms", "revisions", "workspace_artifact_revision", MaxFileBytes, "workspace revision");
    }

    internal bool CanRelease => _privileges.Enabled;

    internal async Task RequireSessionAccessAsync(CancellationToken cancellationToken)
    {
        if (!await _settings.GetWorkSessionsEnabledAsync(cancellationToken))
        {
            throw new SwarmNotFoundException();
        }
    }

    internal Task<SwarmPublication> StageAsync(SwarmDocument document, SwarmTask task, string content, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(content) || Encoding.UTF8.GetByteCount(content) > (task.Budget is null || task.EffectId.HasValue ? MaxBytes : MaxFileBytes))
        {
            throw new SwarmValidationException("The response was empty or exceeded the text artifact limit.");
        }

        var member = SwarmAssignments.Participant(document.State, task.ParticipantId);
        var parent = member.Head ?? document.State.Tasks.LastOrDefault(previous => previous.ParticipantId == member.Id && previous.Result is not null)?.Result;
        return StageRevisionAsync(document, member.ArtifactId, parent, member.Id, task.Id, Encoding.UTF8.GetBytes(content), cancellationToken);
    }

    private async Task<SwarmPublication> StageRevisionAsync(SwarmDocument document, Guid artifactId, SwarmRevision? parent,
        Guid authorId, Guid taskId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var written = await _blobs.WriteAsync(id, document.WorkspaceId, content, cancellationToken);
        return new SwarmPublication
        {
            RevisionId = id,
            ArtifactId = artifactId,
            Number = checked((parent?.Number ?? 0) + 1),
            ParentId = parent?.Id,
            AuthorId = authorId,
            TaskId = taskId,
            SizeBytes = written.ByteCount,
            ContentHash = written.ContentHash
        };
    }

    internal static SwarmRevision Describe(SwarmPublication revision, long sequence, Guid operationId) =>
        new()
        {
            Id = revision.RevisionId,
            Number = revision.Number,
            ParentId = revision.ParentId,
            Sequence = sequence,
            SizeBytes = revision.SizeBytes,
            ContentHash = revision.ContentHash,
            OperationId = operationId
        };

    internal Task<SwarmArtifact> ReadAsync(SwarmDocument document, SwarmTask source, Guid? recipientId, CancellationToken cancellationToken)
    {
        if (source.Result is not { Deleted: false } result || !SwarmAssignments.Authorized(document.State, source)
                                                           || (recipientId.HasValue && recipientId != source.ParticipantId &&
                                                               !SwarmAssignments.CanReadInput(document.State, source, recipientId.Value)))
        {
            throw new SwarmNotFoundException();
        }

        var author = document.State.Participants.Single(member => member.Id == source.ParticipantId);
        return ReadVerifiedAsync(document.WorkspaceId, result, author.ArtifactId, author.Id, source.Id, PlainText, source.Access, cancellationToken);
    }

    internal Task<SwarmArtifact> ReadOwnerAsync(SwarmDocument document, Guid id, CancellationToken cancellationToken)
    {
        var file = document.State.Files.SingleOrDefault(item => item.Revision.Id == id && !item.Revision.Deleted);
        if (file is not null)
        {
            return ReadVerifiedAsync(document.WorkspaceId, file.Revision, file.ArtifactId, document.OwnerId,
                file.Revision.OperationId ?? throw new SwarmNotFoundException(), file.MediaType, null, cancellationToken);
        }

        var source = document.State.Tasks.SingleOrDefault(task => task.Result?.Id == id);
        return source is null && document.State.Session is not null
            ? ReadArchivedAsync(document, id, cancellationToken)
            : ReadAsync(document, source ?? throw new SwarmNotFoundException(), null, cancellationToken);
    }

    private async Task<SwarmArtifact> ReadArchivedAsync(SwarmDocument document, Guid id, CancellationToken cancellationToken)
    {
        var source = await ArchivedTaskAsync(document, id, cancellationToken);
        var author = SwarmAssignments.Participant(document.State, source.ParticipantId);
        return await ReadVerifiedAsync(document.WorkspaceId, source.Result!, author.ArtifactId, author.Id, source.Id, PlainText, source.Access, cancellationToken);
    }

    internal async Task<SwarmTask> ArchivedTaskAsync(SwarmDocument document, Guid id, CancellationToken cancellationToken)
    {
        var task = await ArchivedMetadataAsync(document, id, cancellationToken);
        return SwarmRounds.CanReadArchive(document.State, task) ? task : throw new SwarmNotFoundException();
    }

    internal async Task<SwarmTask> ArchivedMetadataAsync(SwarmDocument document, Guid id, CancellationToken cancellationToken)
    {
        var revision = await _store.ReadRevisionAsync(document.WorkspaceId, id, cancellationToken) ?? throw new SwarmNotFoundException();
        var record = await _store.RoundContainingAsync(document.WorkspaceId, document.OwnerId, revision.Sequence, cancellationToken);
        var source = SwarmRounds.Read(record).Tasks.SingleOrDefault(task => task.Result?.Id == id);
        if (source?.Result is not { } result || result.Sequence != revision.Sequence || source.Id != revision.TaskId
            || result.Number != revision.Number || source.ParticipantId != revision.AuthorId)
        {
            throw new SwarmNotFoundException();
        }

        result.Deleted |= await _store.IsDeletedAsync(document.WorkspaceId, id, cancellationToken);
        source.Archived = true;
        return source;
    }

    private async Task<SwarmArtifact> ReadVerifiedAsync(Guid workspaceId, SwarmRevision result, Guid artifactId,
        Guid authorId, Guid taskId, string mediaType, SwarmAccess? access, CancellationToken cancellationToken)
    {
        var revision = await _store.ReadRevisionAsync(workspaceId, result.Id, cancellationToken);
        if (revision is null || revision.AuthorId != authorId || revision.TaskId != taskId || revision.ArtifactId != artifactId
            || revision.Number != result.Number || revision.ParentId != result.ParentId || revision.SizeBytes != result.SizeBytes
            || result.SizeBytes is <= 0 or > MaxFileBytes || revision.Sequence != result.Sequence
            || (result.OperationId.HasValue && revision.OperationId != result.OperationId)
            || (result.ContentHash is not null && revision.ContentHash != result.ContentHash))
        {
            throw new SwarmNotFoundException();
        }

        var read = await _blobs.ReadAsync(revision.RevisionId, workspaceId, revision.ContentHash, revision.SizeBytes, cancellationToken);
        if (read.Status != ManagedBlobReadStatus.Found)
        {
            throw new SwarmConflictException("The requested revision is missing or failed integrity verification.");
        }

        var binary = mediaType != PlainText;
        return new SwarmArtifact
        {
            Access = access,
            RevisionId = revision.RevisionId,
            ContentHash = revision.ContentHash,
            Content = binary ? Convert.ToBase64String(read.Content.Span) : StrictUtf8.GetString(read.Content.Span),
            MediaType = binary ? Download : PlainText,
            IsBase64 = binary
        };
    }

    internal void Delete(Guid revisionId) =>
        _blobs.DeleteScope(revisionId);

    // Startup runs before the first request or publisher. A failed commit may still have reached disk.
    internal async Task RecoverAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now.AddHours(-1);
        foreach (var batch in _blobs.ListScopeIdsLastWrittenBefore(cutoff).Chunk(256))
        {
            foreach (var id in await _store.UnreferencedAsync(batch, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Delete(id);
            }
        }

        foreach (var session in _sessionBlobs.ListSessionIdsLastWrittenBefore(cutoff))
        {
            foreach (var batch in _sessionBlobs.ListStagedIds(session).Chunk(256))
            {
                foreach (var id in await _store.UnreferencedCopiesAsync(session, batch, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _sessionBlobs.Delete(session, id);
                }
            }
        }
    }
}
