namespace XE_Local_AI_Engine.Client.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmEventConfiguration : IEntityTypeConfiguration<SwarmEvent>
{
    public void Configure(EntityTypeBuilder<SwarmEvent> builder)
    {
        builder.ToTable("swarm_events");
        builder.HasKey(entity => entity.Id);
        builder.Property(entity => entity.Id).HasColumnName("id");
        builder.Property(entity => entity.WorkspaceId).HasColumnName("workspace_id");
        builder.Property(entity => entity.Sequence).HasColumnName("sequence");
        builder.Property(entity => entity.OccurredAtUtc).HasColumnName("occurred_at_utc");
        builder.Property(entity => entity.Kind).HasColumnName("kind").HasMaxLength(48);
        builder.Property(entity => entity.ParticipantId).HasColumnName("participant_id");
        builder.Property(entity => entity.TaskId).HasColumnName("task_id");
        builder.Property(entity => entity.AttemptId).HasColumnName("attempt_id");
        builder.Property(entity => entity.InvocationId).HasColumnName("invocation_id");
        builder.Property(entity => entity.RevisionId).HasColumnName("revision_id");
        builder.Property(entity => entity.RequestHash).HasColumnName("request_hash");
        builder.HasOne<SwarmWorkspace>().WithMany().HasForeignKey(entity => entity.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(entity => new
        {
            entity.Kind,
            entity.RevisionId
        }).HasDatabaseName("ix_swarm_events_revision");
        builder.HasIndex(entity => new
        {
            entity.WorkspaceId,
            entity.Sequence
        }).IsUnique().HasDatabaseName("ux_swarm_events_sequence");
    }
}
