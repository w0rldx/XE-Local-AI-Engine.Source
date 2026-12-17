namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed class SwarmSourceRequest
{
    public required string Kind { get; init; }
    public string? Name { get; init; }
    public string? Text { get; init; }
    public Guid? RevisionId { get; init; }
    public Guid? SourceId { get; init; }
    public string? CollectionId { get; init; }
    public Guid? DocumentId { get; init; }
    public string? Mode { get; init; }
    public int? Start { get; init; }
    public int? End { get; init; }
    public IReadOnlyList<Guid> Audience { get; init; } = [];
}

public sealed class SwarmSource
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Origin { get; init; }
    public required string Digest { get; init; }
    public required int Length { get; init; }
    public required int Bytes { get; init; }
    public required int Parts { get; init; }
    public required bool Partial { get; init; }
    public required long AddedAtUtc { get; init; }
    public Guid? FileRevisionId { get; init; }
    public IReadOnlyList<SwarmKnowledgePin> Pins { get; init; } = [];
    public bool Stale { get; set; }
    public Guid Generation { get; set; }
    public string Mode { get; set; } = "Full";
    public int Start { get; set; }
    public int End { get; set; }
    public IReadOnlyList<Guid> Audience { get; set; } = [];
}

public sealed class SwarmSourcePart
{
    public required Guid SourceId { get; init; }
    public required int Index { get; init; }
    public required int Start { get; init; }
    public required string Digest { get; init; }
    public required string Text { get; init; }
    public required IReadOnlyList<SwarmSourceLocation> Locations { get; init; }
}

public sealed class SwarmSourceLocation
{
    public required int Start { get; init; }
    public int? Page { get; init; }
    public int? Section { get; init; }
    public Guid? ChunkId { get; init; }
}

public sealed class SwarmCoverage
{
    public required Guid SourceId { get; init; }
    public required Guid Generation { get; init; }
    public required string Mode { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required int Total { get; init; }
    public required bool Partial { get; init; }
    public required string Digest { get; init; }
    public long Sequence { get; set; }
    public int Through { get; set; }
    public int Calls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public string? ReductionDigest { get; set; }
    public bool Cited { get; set; }
}

internal sealed class SwarmReduction
{
    public required Guid Generation { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required string InputDigest { get; init; }
    public string? PriorDigest { get; init; }
    public required string Text { get; init; }
    public required SwarmTiming? Timing { get; init; }
}
