namespace XE_Local_AI_Engine.Client.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class WorkspaceArtifactRevisionConfiguration : IEntityTypeConfiguration<WorkspaceArtifactRevision>
{
    public void Configure(EntityTypeBuilder<WorkspaceArtifactRevision> builder)
    {
        builder.ToTable("workspace_artifact_revisions");
        builder.HasKey(entity => entity.Id);
        builder.Property(entity => entity.Id).HasColumnName("id");
        builder.Property(entity => entity.WorkspaceId).HasColumnName("workspace_id");
        builder.Property(entity => entity.ArtifactId).HasColumnName("artifact_id");
        builder.Property(entity => entity.Number).HasColumnName("number");
        builder.Property(entity => entity.ParentId).HasColumnName("parent_id");
        builder.Property(entity => entity.AuthorId).HasColumnName("author_id");
        builder.Property(entity => entity.TaskId).HasColumnName("task_id");
        builder.Property(entity => entity.OperationId).HasColumnName("operation_id");
        builder.Property(entity => entity.Sequence).HasColumnName("sequence");
        builder.Property(entity => entity.SizeBytes).HasColumnName("size_bytes");
        builder.Property(entity => entity.ContentHash).HasColumnName("content_hash");
        builder.HasOne<SwarmWorkspace>().WithMany().HasForeignKey(entity => entity.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(entity => new
        {
            entity.WorkspaceId,
            entity.Sequence
        }).IsUnique().HasDatabaseName("ux_workspace_artifact_revisions_sequence");
        builder.HasIndex(entity => new
        {
            entity.WorkspaceId,
            entity.ArtifactId,
            entity.Number
        }).IsUnique().HasDatabaseName("ux_workspace_artifact_revisions_number");
        builder.HasIndex(entity => new
        {
            entity.WorkspaceId,
            entity.TaskId
        }).IsUnique().HasDatabaseName("ux_workspace_artifact_revisions_task");
    }
}
