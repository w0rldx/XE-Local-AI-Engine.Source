namespace XE_Local_AI_Engine.Client.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class SwarmTemplateConfiguration : IEntityTypeConfiguration<SwarmTemplate>
{
    public void Configure(EntityTypeBuilder<SwarmTemplate> builder)
    {
        builder.ToTable("swarm_templates");
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).HasColumnName("id");
        builder.Property(row => row.OwnerId).HasColumnName("owner_id");
        builder.Property(row => row.Version).HasColumnName("version").IsConcurrencyToken();
        builder.Property(row => row.UpdatedAtUtc).HasColumnName("updated_at_utc");
        builder.Property(row => row.SetupJson).HasColumnName("setup_json");
        builder.HasIndex(row => new
        {
            row.OwnerId,
            row.UpdatedAtUtc,
            row.Id
        }).HasDatabaseName("ix_swarm_templates_owner");
    }
}
