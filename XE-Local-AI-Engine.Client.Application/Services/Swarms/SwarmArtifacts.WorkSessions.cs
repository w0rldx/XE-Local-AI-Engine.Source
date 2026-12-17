namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Buffers;
using System.Text;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.WorkSessions;

public sealed partial class SwarmArtifacts
{
    private static readonly SearchValues<char> InvalidLabelCharacters = SearchValues.Create("/\\:*?\"<>|");

    internal async Task<WorkspaceTransfer> StageCopyAsync(SwarmDocument document, SwarmCommand command, CancellationToken cancellationToken)
    {
        var copy = command.Copy ?? throw new SwarmValidationException("Select the source, destination and audience.");
        await RequireSessionAccessAsync(cancellationToken);
        if (command.Action == "Release" && !CanRelease)
        {
            throw new SwarmNotFoundException();
        }

        if (copy.SourceId == Guid.Empty || copy.SessionId == Guid.Empty || copy.ContentHash is not { Length: 64 }
            || (command.Action == "Import" ? copy.Audience != "PrivateWorkspace" || copy.Name is not null : copy.Audience != "NodeOperators"))
        {
            throw new SwarmValidationException("Confirm this exact copy and its audience.");
        }

        var session = await _sessions.GetAsync(copy.SessionId, cancellationToken);
        if (session.Version != copy.SessionVersion)
        {
            throw new SwarmConflictException("The selected session has changed. Check its current contents.");
        }

        if (command.Action == "Import")
        {
            return await ImportAsync(document, copy, command.OperationId, cancellationToken);
        }

        if (session.Status is not (AgentWorkSessionStatus.Paused or AgentWorkSessionStatus.Draft) || document.State.Releases.Count >= 32)
        {
            throw new SwarmConflictException("Select a draft or paused destination and check the workspace release limit.");
        }

        var name = Label(copy.Name);
        if (document.State.Session is not null && !document.State.Files.Any(item => item.Revision.Id == copy.SourceId))
        {
            var task = SwarmRounds.AllTasks(document.State).FirstOrDefault(item => item.Result?.Id == copy.SourceId)
                       ?? await ArchivedTaskAsync(document, copy.SourceId, cancellationToken);
            if (SwarmAccessRules.Restricted(task))
            {
                throw new SwarmValidationException("A result using private workspace sources cannot be released.");
            }
        }

        var source = await ReadOwnerAsync(document, copy.SourceId, cancellationToken);
        if (!string.Equals(source.ContentHash, copy.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new SwarmConflictException("The selected revision digest does not match.");
        }

        var bytes = source.IsBase64 ? Convert.FromBase64String(source.Content) : StrictUtf8.GetBytes(source.Content);
        ValidateSize(bytes.LongLength);
        var artifactId = Guid.NewGuid();
        var written = await _sessionBlobs.WriteAsync(session.Id, artifactId, bytes, cancellationToken);
        document.State.Releases =
        [
            .. document.State.Releases, new SwarmRelease
            {
                RevisionId = source.RevisionId,
                SessionId = session.Id,
                ArtifactId = artifactId,
                Name = name,
                ContentHash = source.ContentHash,
                Sequence = document.Version + 1
            }
        ];
        return new WorkspaceTransfer
        {
            SessionVersion = session.Version,
            Destination = new AppendWorkSessionArtifactCommand
            {
                SessionId = session.Id,
                ArtifactId = artifactId,
                ExpectedVersion = session.Version,
                OperationId = Guid.NewGuid(),
                Kind = AgentWorkSessionArtifactKind.File,
                Name = name,
                MediaType = source.MediaType,
                ContentSha256 = written.ContentHash,
                SizeBytes = written.ByteCount,
                ManagedReference = written.OpaqueReference
            }
        };
    }

    private async Task<WorkspaceTransfer> ImportAsync(SwarmDocument document, SwarmCopy copy, Guid operationId, CancellationToken cancellationToken)
    {
        if (document.State.Files.Count >= 32)
        {
            throw new SwarmConflictException("The workspace has reached its file revision limit.");
        }

        var source = await _sessions.GetArtifactAsync(copy.SourceId, cancellationToken);
        if (!source.IsValid || source.SessionId != copy.SessionId || !string.Equals(source.ContentSha256, copy.ContentHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new SwarmNotFoundException();
        }

        ValidateSize(source.SizeBytes);
        var name = Label(source.Name);
        var read = await _sessionBlobs.ReadAsync(copy.SessionId, source.Id, source.ContentSha256, source.SizeBytes, cancellationToken);
        if (read.Status != WorkSessionArtifactReadStatus.Found)
        {
            throw new SwarmConflictException("The session artifact is missing or failed verification.");
        }

        var type = SafeType(source.MediaType, read.Content.Span);
        var lineage = document.State.Files.LastOrDefault(file => file.SourceSessionId == copy.SessionId && file.Name == name);
        var parent = lineage?.Revision;
        if (lineage is not null && document.State.Session is not null)
        {
            // Rollover prunes deleted copies from the board, but a deleted head still anchors the revision chain.
            var head = await _store.ReadHeadAsync(document.WorkspaceId, lineage.ArtifactId, cancellationToken)
                       ?? throw new SwarmConflictException("The selected file history is incomplete.");
            parent = Describe(head, head.Sequence, head.OperationId);
        }

        var revision = await StageRevisionAsync(document, lineage?.ArtifactId ?? Guid.NewGuid(), parent, document.OwnerId,
            operationId, read.Content, cancellationToken);
        document.State.Files =
        [
            .. document.State.Files, new SwarmFile
            {
                ArtifactId = revision.ArtifactId,
                Revision = Describe(revision, document.Version + 1, operationId),
                SourceSessionId = copy.SessionId,
                SourceArtifactId = source.Id,
                SessionVersion = copy.SessionVersion,
                Name = name,
                MediaType = type
            }
        ];

        return new WorkspaceTransfer
        {
            SessionVersion = copy.SessionVersion,
            Source = source,
            Imported = revision
        };
    }

    internal Task NotifyAsync(WorkspaceTransfer transfer, CancellationToken cancellationToken) =>
        transfer.Destination is { } copy && transfer.CommittedSequence > 0
            ? _publisher.PublishAsync(copy.SessionId, transfer.CommittedSequence, WorkSessionChangeKind.Artifact, cancellationToken)
            : Task.CompletedTask;

    private void ValidateSize(long bytes)
    {
        if (bytes is <= 0 or > MaxFileBytes || bytes > _options.MaxArtifactBytes)
        {
            throw new SwarmValidationException("This file is empty or exceeds the workspace or session limit.");
        }
    }

    private static string Label(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name != name.Trim() || name is "." or ".."
            || name.Any(char.IsControl) || name.AsSpan().ContainsAny(InvalidLabelCharacters))
        {
            throw new SwarmValidationException("Choose a short file name without a path or control characters.");
        }

        return name;
    }

    private static string SafeType(string mediaType, ReadOnlySpan<byte> content)
    {
        var bare = mediaType.Split(';')[0].Trim().ToUpperInvariant();
        if (bare is not ("TEXT/PLAIN" or "TEXT/MARKDOWN" or "TEXT/CSV" or "APPLICATION/JSON" or "TEXT/X-PYTHON" or "TEXT/X-CSHARP"))
        {
            return Download;
        }

        try
        {
            _ = StrictUtf8.GetCharCount(content);
            return content.Contains((byte)0) ? Download : PlainText;
        }
        catch (DecoderFallbackException)
        {
            return Download;
        }
    }
}
