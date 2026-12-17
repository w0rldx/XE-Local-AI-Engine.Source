namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text.Json.Serialization;

public sealed class SwarmToolOffer
{
    public required Guid ParticipantId { get; init; }
    public required string Name { get; init; }
    public required string ParameterSchema { get; init; }
}

public sealed class SwarmProposal
{
    public required Guid TaskId { get; init; }
    public required string Kind { get; init; }
    public required string Target { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArgumentsJson { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DisplaySummary { get; init; }
}

public sealed class SwarmDecision
{
    public required Guid EffectId { get; init; }
    public required string Digest { get; init; }
}

public sealed class SwarmEffect
{
    // This random identifier is the nonce for one approval and one dispatch.
    public required Guid Id { get; init; }
    public required Guid ParticipantId { get; init; }
    public required SwarmProposal Request { get; init; }
    public required string Destination { get; init; }
    public required string Audience { get; init; }
    public required string Digest { get; init; }
    public required IReadOnlyList<Guid> Lineage { get; init; }
    public required long CreatedAtUtc { get; init; }
    public required long ExpiresAtUtc { get; init; }
    public Guid? InvocationId { get; set; }
    public long? ApprovedAtUtc { get; set; }
    public long? ClaimedAtUtc { get; set; }
    public string Status { get; set; } = "Proposed";
}
