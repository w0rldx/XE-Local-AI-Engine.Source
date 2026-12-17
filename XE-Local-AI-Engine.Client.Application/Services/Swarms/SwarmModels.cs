namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Persistence.Stores;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SwarmBudget
{
    public int? ContextTokens { get; init; }
    public int? MaxOutputTokens { get; init; }
    public int? TimeoutSeconds { get; init; }
}

public sealed class SwarmParticipantBudget
{
    public required Guid ParticipantId { get; init; }
    public required SwarmBudget Budget { get; init; }
}

public sealed class SwarmRoundBudget
{
    public SwarmBudget? Defaults { get; init; }
    public IReadOnlyList<SwarmParticipantBudget> Participants { get; init; } = [];
}

public sealed class SwarmRosterEntry
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmBudget? Budget { get; init; }

    public required Guid DefinitionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DefinitionVersion { get; init; }

    public required string Label { get; init; }
    public required string Objective { get; init; }
    public string? ReasoningEffort { get; init; }
    public IReadOnlyList<int> ReadFrom { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
}

public sealed class SwarmSetup
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmTemplateChoice? Template { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ContinueRounds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmBudget? Budget { get; init; }

    public required Guid OperationId { get; init; }
    public required string Title { get; init; }
    public required string Model { get; init; }
    public required string Assignment { get; init; }
    public required IReadOnlyList<SwarmRosterEntry> Participants { get; init; }
}

public sealed class SwarmCommand
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmFactRequest? Fact { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmSourceRequest? Source { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmRoundPlan? Plan { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmRunLimits? Limits { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmRoundBudget? RoundBudget { get; init; }

    public required Guid OperationId { get; init; }
    public required long ExpectedVersion { get; init; }
    public required string Action { get; init; }
    public Guid? ParticipantId { get; init; }
    public Guid? SenderId { get; init; }
    public string? Text { get; init; }
    public IReadOnlyList<Guid> InputTaskIds { get; init; } = [];

    // Absent extensions must not change the idempotency fingerprint of a previously committed command.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmRosterEntry? Invite { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TaskId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmProposal? Proposal { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmDecision? Decision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmKnowledgeRequest? Knowledge { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PromotionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmCopy? Copy { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmRoute? Route { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SwarmCondition? WaitFor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RevisionId { get; init; }
}

public sealed class SwarmSummary
{
    public required Guid WorkspaceId { get; init; }
    public required string Title { get; init; }
    public required string Status { get; init; }
    public required long UpdatedAtUtc { get; init; }
}

public sealed class SwarmDetail
{
    public required Guid WorkspaceId { get; init; }
    public required long Version { get; init; }
    public required SwarmState State { get; init; }
    public int? ActiveSwarmSlots { get; init; }
    public int? TotalSwarmSlots { get; init; }
    public bool CanRelease { get; init; }
    public bool CanManageMembers { get; init; }
    public IReadOnlyList<string> KnowledgeDestinations { get; init; } = [];
    public IReadOnlyList<SwarmToolOffer> ToolOffers { get; init; } = [];
    public IReadOnlyList<string> SummaryTargets { get; init; } = [];
    public IReadOnlyList<string> ProviderTargets { get; init; } = [];
    public IReadOnlyList<Guid> RestrictedRevisions { get; init; } = [];
    public IReadOnlyDictionary<Guid, Guid[]>? FactIdsByParticipant { get; init; }
}

public sealed class SwarmState
{
    public SwarmSession? Session { get; set; }
    public SwarmBudget? Budget { get; init; }
    public SwarmRoundBudget? RoundBudget { get; set; }
    public required string Title { get; init; }
    public required string Model { get; init; }
    public required string Assignment { get; init; }
    public required IReadOnlyList<SwarmParticipant> Participants { get; set; }
    public required IReadOnlyList<SwarmGrant> Grants { get; set; }
    public required IReadOnlyList<SwarmTask> Tasks { get; set; }
    public IReadOnlyList<SwarmNote> Notes { get; set; } = [];
    public IReadOnlyList<SwarmPromotion> Promotions { get; set; } = [];
    public IReadOnlyList<SwarmEffect> Effects { get; set; } = [];
    public IReadOnlyList<SwarmPost> Posts { get; set; } = [];
    public IReadOnlyList<SwarmDelivery> Deliveries { get; set; } = [];
    public IReadOnlyList<SwarmFile> Files { get; set; } = [];
    public IReadOnlyList<SwarmRelease> Releases { get; set; } = [];
    public IReadOnlyList<SwarmTopicSubscription> Subscriptions { get; set; } = [];
    public string Status { get; set; } = "Paused";
    public string? Reason { get; set; }
    public long? DeadlineUtc { get; set; }
    public int Attempts { get; set; }
    public int NextParticipant { get; set; }
}

public sealed class SwarmParticipant
{
    public SwarmRevision? Head { get; set; }
    public long ReadThrough { get; set; }
    public int FamilyAttempts { get; set; }
    public Guid? LastRoundTaskId { get; set; }
    public Guid HistoryGeneration { get; set; }
    public string? AnswerDigest { get; set; }
    public SwarmMemoryCursor? Memory { get; set; }
    public long SkipThrough { get; set; }
    public int? LastWindow { get; set; }
    public SwarmBudget? Budget { get; init; }
    public required Guid Id { get; init; }
    public required Guid DefinitionId { get; init; }
    public required int DefinitionVersion { get; init; }
    public string? Model { get; init; }
    public string? ModelFingerprint { get; init; }
    public Guid? ParentId { get; init; }
    public Guid? ParentTaskId { get; init; }
    public long? ParentDeadlineUtc { get; init; }
    public bool Retired { get; set; }
    public required Guid ArtifactId { get; init; }
    public required string Label { get; init; }
    public required string Objective { get; init; }
    public required string? ReasoningEffort { get; init; }
}

public sealed class SwarmGrant
{
    public Guid Generation { get; set; }
    public required Guid SenderId { get; init; }
    public required Guid RecipientId { get; init; }
    public bool Enabled { get; set; } = true;
}

public sealed class SwarmDelivery
{
    public required Guid Id { get; init; }
    public required Guid RecipientId { get; init; }
    public required long Sequence { get; init; }
    public Guid? SenderId { get; init; }
    public Guid? SourceTaskId { get; init; }
    public Guid? SubscriptionId { get; init; }
    public Guid? PostId { get; init; }
    public Guid? ConsumedBy { get; set; }
    public bool Revoked { get; set; }
    public Guid? RevisionId { get; init; }
    public string? Text { get; init; }
}

public sealed class SwarmTask
{
    public IReadOnlyList<SwarmFactPin> PinnedFacts { get; set; } = [];
    public IReadOnlyList<SwarmCoverage> Coverage { get; set; } = [];
    public long Round { get; set; } = 1;
    public SwarmAccess? Access { get; set; }
    public SwarmRole? Role { get; set; }
    public string? Maintenance { get; init; }
    public SwarmMemoryCursor? Progress { get; set; }
    public string? Step { get; set; }
    public bool UsesMemory { get; set; }
    public long RebuildThrough { get; set; }
    public long OmittedTurns { get; set; }
    public int? PressurePercent { get; set; }
    public bool Archived { get; set; }
    public SwarmBudget? Budget { get; set; }
    public required Guid Id { get; init; }
    internal bool Unfinished => Result is null && Status is not ("Withdrawn" or "Retired" or "Cancelled");
    public required Guid ParticipantId { get; init; }
    public required string Instruction { get; init; }
    public required IReadOnlyList<Guid> InputTaskIds { get; init; }
    public SwarmRoute? Route { get; init; }
    public SwarmCondition? WaitFor { get; init; }
    public IReadOnlyList<Guid> HistoryTaskIds { get; set; } = [];
    public IReadOnlyList<Guid> DeliveryIds { get; set; } = [];
    public string Status { get; set; } = "Waiting";
    public int Attempts { get; set; }
    public Guid? EffectId { get; set; }
    public string? ChildRequest { get; set; }
    public long? ChildDeadlineUtc { get; set; }
    public long ReadThrough { get; set; }
    public Guid? AttemptId { get; set; }
    public Guid? InvocationId { get; set; }
    public long? QueuedAtUtc { get; set; }
    public long? StartedAtUtc { get; set; }
    public long? ExpiresAtUtc { get; set; }
    public long? CompletedAtUtc { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public long? FirstFragmentMs { get; set; }
    public SwarmTiming? Timing { get; set; }
    public SwarmRevision? Result { get; set; }
}

public sealed class SwarmRevision
{
    public required Guid Id { get; init; }
    public required long Number { get; init; }
    public required Guid? ParentId { get; init; }
    public required long Sequence { get; init; }
    public required long SizeBytes { get; init; }
    public Guid? OperationId { get; init; }
    public string? ContentHash { get; init; }
    public bool Deleted { get; set; }
}

public sealed class SwarmArtifact
{
    internal SwarmAccess? Access { get; init; }
    public required Guid RevisionId { get; init; }
    public required string MediaType { get; init; }
    public required string ContentHash { get; init; }
    public required string Content { get; init; }
    public bool IsBase64 { get; init; }
}

internal sealed class SwarmDocument
{
    public List<SwarmRecord> Records { get; } = [];
    public required Guid OwnerId { get; init; }
    public required Guid WorkspaceId { get; init; }
    public required long Version { get; init; }
    public required SwarmState State { get; init; }
}

internal sealed class SwarmAttempt
{
    public string? Facts { get; init; }
    public string? Material { get; init; }
    public SwarmStep? Step { get; init; }
    public string? Summary { get; init; }
    public bool PrivatePreview { get; init; }
    public int InputTokenLimit { get; init; } = SwarmMemory.DefaultWindow;
    public string? ToolName { get; init; }
    public bool DisplaySummary { get; init; }
    public required Guid WorkspaceId { get; init; }
    public required Guid TaskId { get; init; }
    public required Guid ParticipantId { get; init; }
    public required Guid AttemptId { get; init; }
    public required Guid InvocationId { get; init; }
    public required long ExpiresAtUtc { get; init; }
}

internal sealed class SwarmAnswer
{
    public string? FinishReason { get; init; }
    public required string Content { get; init; }
    public required int? InputTokens { get; init; }
    public required int? OutputTokens { get; init; }
    public required long? FirstFragmentMs { get; init; }
    public SwarmTiming? Timing { get; init; }
}

/// <summary>Non-content measurements of the completed generation. First event times are relative to the permit grant.</summary>
public sealed class SwarmTiming
{
    public string? FinishReason { get; set; }
    public int? ContextTokens { get; set; }
    public int? ReservedTokens { get; set; }
    public int? TimeoutSeconds { get; set; }
    public long PermitWaitMs { get; init; }
    public long? ModelReadyMs { get; set; }
    public long? FirstReasoningMs { get; set; }
    public long ElapsedMs { get; set; }
    public double? TokensPerSecond { get; set; }
    public int? Slot { get; set; }
    public string? Admission { get; set; }
}
