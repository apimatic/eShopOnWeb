using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.ProviderClientId).HasMaxLength(64);
    }
}

public class StudioOperationConfiguration : IEntityTypeConfiguration<StudioOperation>
{
    public void Configure(EntityTypeBuilder<StudioOperation> builder)
    {
        builder.ToTable("StudioOperations");
        builder.HasKey(o => o.Key);
        builder.Property(o => o.Key).HasMaxLength(450);
        builder.Property(o => o.State).HasMaxLength(16).IsRequired();
        builder.Property(o => o.ResultId).HasMaxLength(64);
        builder.Property(o => o.ClientKey).HasMaxLength(256);
    }
}
