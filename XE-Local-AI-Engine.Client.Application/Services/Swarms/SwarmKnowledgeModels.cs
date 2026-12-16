namespace XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SwarmKnowledgeRequest
{
    public required Guid RevisionId { get; init; }
    public required string ContentHash { get; init; }
    public required string Kind { get; init; }
    public string? CollectionId { get; init; }
    public string? Audience { get; init; }
    public bool RetainCopy { get; init; }
}

public sealed class SwarmNote
{
    public required Guid RevisionId { get; init; }
    public required string ContentHash { get; init; }
    public required string Kind { get; init; }
    public required long CreatedAtUtc { get; init; }
    public bool Withdrawn { get; set; }
}

public sealed class SwarmPromotion
{
    public required Guid Id { get; init; }
    public required SwarmKnowledgeRequest Release { get; init; }
    public required long ClaimedAtUtc { get; init; }
    public Guid? DocumentId { get; set; }
    public bool Duplicate { get; set; }
    public string Status { get; set; } = "Indeterminate";
    public string? IndexStatus { get; set; }
}
