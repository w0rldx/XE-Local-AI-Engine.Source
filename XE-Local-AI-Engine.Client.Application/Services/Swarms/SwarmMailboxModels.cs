namespace XE_Local_AI_Engine.Client.Services.Swarms;

/// <summary>The owner chooses a route. A model supplies only the content for that one route.</summary>
public sealed class SwarmRoute
{
    public required string Kind { get; init; }
    public required IReadOnlyList<Guid> Recipients { get; init; }
    public int SchemaVersion { get; init; } = 1;
    public string? Key { get; init; }
    public long? ExpectedVersion { get; init; }
    public Guid? ReplyTo { get; init; }
    public int LifetimeMinutes { get; init; } = 30;
}

public sealed class SwarmCondition
{
    public required string Kind { get; init; }
    public Guid? SenderId { get; init; }
    public string? Key { get; init; }
}

public sealed class SwarmPost
{
    public required Guid Id { get; init; }
    public required long Sequence { get; init; }
    public required long CreatedAtUtc { get; init; }
    public required long ExpiresAtUtc { get; init; }
    public required string Kind { get; init; }
    public required int SchemaVersion { get; init; }
    public required int Hops { get; init; }
    public Guid? ParentId { get; init; }
    public string? Key { get; init; }
    public long? Version { get; init; }
    public Guid? SenderId { get; init; }
    public Guid? SourceTaskId { get; init; }
    public Guid? RevisionId { get; init; }
    public string? Text { get; init; }
}
