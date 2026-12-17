namespace XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmTemplate
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public long Version { get; set; }
    public long UpdatedAtUtc { get; set; }
    public byte[] SetupJson { get; set; } = null!;
}
