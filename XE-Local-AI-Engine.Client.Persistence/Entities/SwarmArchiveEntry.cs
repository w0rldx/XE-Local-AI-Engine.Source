namespace XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmArchiveEntry
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid OwnerId { get; set; }
    public string Kind { get; set; } = null!;
    public Guid ParentId { get; set; }
    public long Ordinal { get; set; }
    public long Sequence { get; set; }
    public byte[] Payload { get; set; } = null!;
}
