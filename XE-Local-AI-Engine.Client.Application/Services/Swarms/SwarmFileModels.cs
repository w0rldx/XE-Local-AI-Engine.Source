namespace XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SwarmCopy
{
    public required Guid SessionId { get; init; }
    public required long SessionVersion { get; init; }
    public required Guid SourceId { get; init; }
    public required string ContentHash { get; init; }
    public required string Audience { get; init; }
    public string? Name { get; init; }
}

public sealed class SwarmFile
{
    public required Guid ArtifactId { get; init; }
    public required string Name { get; init; }
    public required string MediaType { get; init; }
    public required Guid SourceSessionId { get; init; }
    public required Guid SourceArtifactId { get; init; }
    public required long SessionVersion { get; init; }
    public required SwarmRevision Revision { get; init; }
}

public sealed class SwarmRelease
{
    public required Guid RevisionId { get; init; }
    public required Guid SessionId { get; init; }
    public required Guid ArtifactId { get; init; }
    public required string Name { get; init; }
    public required string ContentHash { get; init; }
    public required long Sequence { get; init; }
}

public sealed class SwarmTopicSubscription
{
    public required Guid Id { get; init; }
    public required Guid RecipientId { get; init; }
    public required string Topic { get; init; }
    public Guid? SenderId { get; init; }
    public Guid? RevisionId { get; init; }
    public long AcknowledgedThrough { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class SwarmPrivileges
{
    internal bool Automatic { get; init; }
    public bool Enabled { get; internal init; }
    internal bool ComputeEnabled { get; init; }
    internal bool AllowSummaries { get; init; }
    internal Guid BootId { get; } = Guid.NewGuid();
}
