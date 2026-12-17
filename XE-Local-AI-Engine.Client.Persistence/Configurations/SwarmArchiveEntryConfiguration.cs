namespace XE_Local_AI_Engine.Client.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmArchiveEntryConfiguration : IEntityTypeConfiguration<SwarmArchiveEntry>
{
    public void Configure(EntityTypeBuilder<SwarmArchiveEntry> builder)
    {
        builder.ToTable("swarm_archive");
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).HasColumnName("id");
        builder.Property(row => row.WorkspaceId).HasColumnName("workspace_id");
        builder.Property(row => row.OwnerId).HasColumnName("owner_id");
        builder.Property(row => row.Kind).HasColumnName("kind").HasMaxLength(32);
        builder.Property(row => row.ParentId).HasColumnName("parent_id");
        builder.Property(row => row.Ordinal).HasColumnName("ordinal");
        builder.Property(row => row.Sequence).HasColumnName("sequence");
        builder.Property(row => row.Payload).HasColumnName("payload");
        builder.HasOne<SwarmWorkspace>().WithMany().HasForeignKey(row => row.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(row => new
        {
            row.WorkspaceId,
            row.Kind,
            row.ParentId,
            row.Ordinal
        }).IsUnique().HasDatabaseName("ux_swarm_archive_ordinal");
        builder.HasIndex(row => new
        {
            row.WorkspaceId,
            row.Kind,
            row.Sequence
        }).HasDatabaseName("ix_swarm_archive_sequence");
    }
}
