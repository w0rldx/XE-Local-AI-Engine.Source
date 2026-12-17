namespace XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SwarmFactRequest
{
    public required string Kind { get; init; }
    public required string Key { get; init; }
    public required string ExpectedVersion { get; init; }
    public string? Type { get; init; }
    public string? Value { get; init; }
    public IReadOnlyList<Guid> Audience { get; init; } = [];
    public Guid? RevisionId { get; init; }
    public Guid? SourceId { get; init; }
    public Guid? PostId { get; init; }
    public string? RestoreVersion { get; init; }
}

public sealed class SwarmFact
{
    public required Guid Id { get; init; }
    public required Guid Generation { get; init; }
    public required string Kind { get; init; }
    public required string Key { get; init; }
    public required string Version { get; init; }
    public required string Type { get; init; }
    public required string Digest { get; init; }
    public required int Length { get; init; }
    public required long UpdatedAtUtc { get; init; }
    public required Guid OwnerId { get; init; }
    public required IReadOnlyList<Guid> Audience { get; init; }
    public Guid? RevisionId { get; init; }
    public Guid? AuthorId { get; init; }
    public Guid? SourceId { get; init; }
    public Guid? PostId { get; init; }
    public string? RestoredFrom { get; init; }
    public SwarmAccess? Access { get; init; }
    public bool Withdrawn { get; init; }
}

public sealed class SwarmFactReading
{
    public required SwarmFact Fact { get; init; }
    public required string Value { get; init; }
}

public sealed class SwarmFactPin
{
    public required Guid Id { get; init; }
    public required Guid Generation { get; init; }
    public required string Key { get; init; }
    public required string Version { get; init; }
    public required string Digest { get; init; }
    public required int Length { get; init; }
}
