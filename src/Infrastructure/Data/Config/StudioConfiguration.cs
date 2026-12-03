using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.Username);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(100);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20);
    }
}

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(450);
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
    }
}
