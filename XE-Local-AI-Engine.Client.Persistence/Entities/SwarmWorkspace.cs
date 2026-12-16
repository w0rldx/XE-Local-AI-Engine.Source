namespace XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmWorkspace
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public long Version { get; set; }
    public bool IsActive { get; set; }
    public long UpdatedAtUtc { get; set; }
    public byte[] StateJson { get; set; } = [];
}
