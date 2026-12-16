namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class ListSwarmsRequest
{
    public int Offset { get; init; }
}

public sealed class SwarmRequest
{
    public Guid WorkspaceId { get; init; }
}

public sealed class SwarmCommandRequest
{
    public Guid WorkspaceId { get; init; }
    public required SwarmCommand Command { get; init; }
}

public sealed class SwarmArtifactRequest
{
    public Guid WorkspaceId { get; init; }
    public Guid RevisionId { get; init; }
}

public sealed class SwarmEventsRequest
{
    public Guid WorkspaceId { get; init; }
    public long After { get; init; }
}

public sealed class ListSwarmsResponse
{
    public required IReadOnlyList<SwarmSummary> Workspaces { get; init; }
}

public sealed class SwarmEventsResponse
{
    public required IReadOnlyList<SwarmEventResponse> Events { get; init; }
}

public sealed class SwarmEventResponse
{
    public required Guid WorkspaceId { get; init; }
    public required long Sequence { get; init; }
    public required Guid OperationId { get; init; }
    public required long OccurredAtUtc { get; init; }
    public required string Kind { get; init; }
    public required Guid? ParticipantId { get; init; }
    public required Guid? TaskId { get; init; }
    public required Guid? AttemptId { get; init; }
    public required Guid? InvocationId { get; init; }
    public required Guid? RevisionId { get; init; }
}
