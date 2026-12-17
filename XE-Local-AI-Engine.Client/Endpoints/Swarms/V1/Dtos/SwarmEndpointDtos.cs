namespace XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;

using System.ComponentModel.DataAnnotations;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class ListSwarmsRequest
{
    public int Offset { get; init; }
}

public sealed class DeleteSwarmTemplateRequest
{
    public Guid TemplateId { get; init; }
    public string Version { get; init; } = string.Empty;
}

public sealed class ListSwarmTemplatesResponse
{
    public required IReadOnlyList<SwarmTemplateDetail> Templates { get; init; }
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

public sealed class SwarmUploadRequest
{
    public Guid WorkspaceId { get; init; }
    public Guid OperationId { get; init; }
    public long ExpectedVersion { get; init; }

    // OpenAPI only. Automatic form binding is disabled.
    [Required]
    public IFormFile File { get; init; } = null!;
}

public sealed class SwarmFactVersionRequest
{
    public Guid WorkspaceId { get; init; }
    public Guid FactId { get; init; }
    public required string Version { get; init; }
}

public sealed class SwarmPartRequest
{
    public Guid WorkspaceId { get; init; }
    public Guid SourceId { get; init; }
    public int Index { get; init; }
}

public sealed class SwarmMemoryRequest
{
    public Guid WorkspaceId { get; init; }
    public Guid ParticipantId { get; init; }
}

public sealed class SwarmRoundRequest
{
    public Guid WorkspaceId { get; init; }
    public string Ordinal { get; init; } = string.Empty;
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
