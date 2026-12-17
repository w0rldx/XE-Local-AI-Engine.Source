namespace XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class WorkspaceArtifactRevision
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid ArtifactId { get; set; }
    public long Number { get; set; }
    public Guid? ParentId { get; set; }
    public Guid AuthorId { get; set; }
    public Guid TaskId { get; set; }
    public Guid OperationId { get; set; }
    public long Sequence { get; set; }
    public long SizeBytes { get; set; }
    public byte[] ContentHash { get; set; } = [];
}
