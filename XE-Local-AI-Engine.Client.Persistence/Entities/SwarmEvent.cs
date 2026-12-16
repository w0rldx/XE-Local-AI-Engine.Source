namespace XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmEvent
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public long Sequence { get; set; }
    public long OccurredAtUtc { get; set; }
    public string Kind { get; set; } = string.Empty;
    public Guid? ParticipantId { get; set; }
    public Guid? TaskId { get; set; }
    public Guid? AttemptId { get; set; }
    public Guid? InvocationId { get; set; }
    public Guid? RevisionId { get; set; }
    public byte[] RequestHash { get; set; } = [];
}
