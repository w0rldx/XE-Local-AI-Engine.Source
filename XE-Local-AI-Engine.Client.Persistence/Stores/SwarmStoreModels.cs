namespace XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed class SwarmSnapshot
{
    public required Guid WorkspaceId { get; init; }
    public required Guid OwnerId { get; init; }
    public required long Version { get; init; }
    public required long UpdatedAtUtc { get; init; }
    public required ReadOnlyMemory<byte> StateJson { get; init; }
}

public sealed class SwarmRecord
{
    public required Guid Id { get; init; }
    public required string Kind { get; init; }
    public required Guid ParentId { get; init; }
    public required long Ordinal { get; init; }
    public required ReadOnlyMemory<byte> Payload { get; init; }
}

public sealed class SwarmKnowledgePin
{
    public required Guid ChunkId { get; init; }
    public required Guid DocumentId { get; init; }
    public required string CollectionId { get; init; }
    public required long UpdatedAtUtc { get; init; }
    public required string DocumentDigest { get; init; }
    public required string Digest { get; init; }
    public required int Index { get; init; }
    public int? Page { get; init; }
}

public sealed class SwarmTemplateSnapshot
{
    public required Guid Id { get; init; }
    public required long Version { get; init; }
    public required long UpdatedAtUtc { get; init; }
    public required ReadOnlyMemory<byte> SetupJson { get; init; }
}

public sealed class SwarmChange
{
    public IReadOnlyList<SwarmKnowledgePin> KnowledgePins { get; init; } = [];
    public IReadOnlyList<SwarmRecord> Records { get; init; } = [];
    public required Guid WorkspaceId { get; init; }
    public required Guid OwnerId { get; init; }
    public required long ExpectedVersion { get; init; }
    public required Guid OperationId { get; init; }
    public required ReadOnlyMemory<byte> RequestHash { get; init; }
    public required ReadOnlyMemory<byte> StateJson { get; init; }
    public required bool IsActive { get; init; }
    public Guid? TemplateId { get; init; }
    public long TemplateVersion { get; init; }
    public IReadOnlyCollection<KeyValuePair<Guid, int>> DefinitionVersions { get; init; } = [];
    public required string Kind { get; init; }
    public Guid? ParticipantId { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? AttemptId { get; init; }
    public Guid? InvocationId { get; init; }
    public SwarmPublication? Publication { get; init; }
    public Guid? RevisionId { get; init; }
    public WorkspaceTransfer? Transfer { get; init; }
}

/// <summary>One side of an atomic copy. A session never gets the private workspace's identifiers.</summary>
public sealed class WorkspaceTransfer
{
    public required long SessionVersion { get; init; }
    public SwarmPublication? Imported { get; init; }
    public WorkSessionArtifactSnapshot? Source { get; init; }
    public AppendWorkSessionArtifactCommand? Destination { get; init; }
    public long CommittedSequence { get; internal set; }
}

public sealed class SwarmPublication
{
    public required Guid RevisionId { get; init; }
    public required Guid ArtifactId { get; init; }
    public required long Number { get; init; }
    public required Guid? ParentId { get; init; }
    public required Guid AuthorId { get; init; }
    public required Guid TaskId { get; init; }
    public required long SizeBytes { get; init; }
    public required string ContentHash { get; init; }
    public Guid OperationId { get; init; }
    public long Sequence { get; init; }
}

public sealed class SwarmJournalEntry
{
    public bool Replayed { get; init; }
    public required Guid WorkspaceId { get; init; }
    public required long Sequence { get; init; }
    public required Guid OperationId { get; init; }
    public required long OccurredAtUtc { get; init; }
    public required string Kind { get; init; }
    public Guid? ParticipantId { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? AttemptId { get; init; }
    public Guid? InvocationId { get; init; }
    public Guid? RevisionId { get; init; }
}
