namespace XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SwarmMemoryCursor
{
    public required long Sequence { get; init; }
    public required long Through { get; init; }
    public required int Offset { get; init; }
    public required int Length { get; init; }
    public required string Digest { get; init; }
    public required Guid SourceId { get; init; }
    public required SwarmAccess Access { get; init; }
    public required string Model { get; init; }
    public required int? InputTokens { get; init; }
    public required int? OutputTokens { get; init; }
    public required SwarmTiming? Timing { get; init; }
    public required string FinishReason { get; init; }
    public long Omitted { get; init; }
}

public sealed class SwarmMemoryReading
{
    public required SwarmMemoryCursor Cursor { get; init; }
    public required string Text { get; init; }
    public required string InputDigest { get; init; }
    public string? PriorDigest { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required int Total { get; init; }
}

internal sealed class SwarmStep
{
    public string Kind { get; init; } = "Compact";
    public required string Instructions { get; init; }
    public required string Input { get; init; }
    public required Guid SourceId { get; init; }
    public required long Number { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required int Total { get; init; }
    public required int MaxOutputTokens { get; init; }
    public required int MaxChars { get; init; }
    public required SwarmAccess Access { get; init; }
    public string? PriorDigest { get; init; }
    public long Omitted { get; init; }
}
