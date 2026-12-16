namespace XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SwarmUpdateEventArgs : EventArgs
{
    public required Guid WorkspaceId { get; init; }
    public required long Version { get; init; }
    public Guid? ParticipantId { get; init; }
    public Guid? TaskId { get; init; }
    public Guid? AttemptId { get; init; }
    public Guid? InvocationId { get; init; }
    public long Fragment { get; init; }
    public int? Slot { get; init; }
    public int? TotalSwarmSlots { get; init; }
    public string? Channel => Text is null ? null : "answer";
    public string? Text { get; init; }
}
