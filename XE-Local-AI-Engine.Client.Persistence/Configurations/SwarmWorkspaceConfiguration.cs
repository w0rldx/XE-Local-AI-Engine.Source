namespace XE_Local_AI_Engine.Client.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmWorkspaceConfiguration : IEntityTypeConfiguration<SwarmWorkspace>
{
    public void Configure(EntityTypeBuilder<SwarmWorkspace> builder)
    {
        builder.ToTable("swarm_workspaces");
        builder.HasKey(entity => entity.Id);
        builder.Property(entity => entity.Id).HasColumnName("id");
        builder.Property(entity => entity.OwnerId).HasColumnName("owner_id");
        builder.Property(entity => entity.Version).HasColumnName("version").IsConcurrencyToken();
        builder.Property(entity => entity.IsActive).HasColumnName("is_active");
        builder.Property(entity => entity.UpdatedAtUtc).HasColumnName("updated_at_utc");
        builder.Property(entity => entity.StateJson).HasColumnName("state_json");
        builder.HasIndex(entity => new
        {
            entity.IsActive,
            entity.UpdatedAtUtc,
            entity.Id
        }).HasDatabaseName("ix_swarm_workspaces_ready");
        builder.HasIndex(entity => new
        {
            entity.OwnerId,
            entity.UpdatedAtUtc
        }).HasDatabaseName("ix_swarm_workspaces_updated");
    }
}
