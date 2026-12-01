namespace XE_Local_AI_Engine.Client.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using XE_Local_AI_Engine.Client.Persistence.Entities;

internal sealed class ModelLaunchOptionsConfiguration : IEntityTypeConfiguration<ModelLaunchOptions>
{
    public void Configure(EntityTypeBuilder<ModelLaunchOptions> builder)
    {
        builder.ToTable("model_launch_options");
        builder.HasKey(entity => entity.ModelName);

        builder.Property(entity => entity.ModelName)
               .HasColumnName("model_name")
               .UseCollation("NOCASE");

        builder.Property(entity => entity.Threads)
               .HasColumnName("threads");

        builder.Property(entity => entity.ThreadsBatch)
               .HasColumnName("threads_batch");

        builder.Property(entity => entity.UpdatedAtUtc)
               .HasColumnName("updated_at_utc");
    }
}
