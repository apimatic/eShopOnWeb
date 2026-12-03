using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(300).ValueGeneratedNever();
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(20);
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
        builder.Property(c => c.Version).IsConcurrencyToken();
        builder.Property(c => c.OwnerUserKey).IsRequired().HasMaxLength(256);
        builder.Property(c => c.PublicId).IsRequired().HasMaxLength(40);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(100);
        builder.HasIndex(c => c.PublicId).IsUnique();
        builder.HasIndex(c => c.OwnerUserKey);
    }
}
