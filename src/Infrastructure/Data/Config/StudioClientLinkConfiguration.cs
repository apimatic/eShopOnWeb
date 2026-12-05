using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(l => l.IdentityKey);
        builder.Property(l => l.IdentityKey).HasMaxLength(256);
        builder.Property(l => l.Status).IsRequired().HasMaxLength(20).IsConcurrencyToken();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.CreatedUtc).IsConcurrencyToken();
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.ToTable("StudioBookingClaims");
        builder.HasKey(c => c.ClaimKey);
        builder.Property(c => c.ClaimKey).HasMaxLength(256);
        builder.Property(c => c.Kind).IsRequired().HasMaxLength(20);
        builder.Property(c => c.OwnerKey).IsRequired().HasMaxLength(256);
        builder.Property(c => c.ProviderClientId).IsRequired().HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20).IsConcurrencyToken();
        builder.Property(c => c.ProviderBookingId).HasMaxLength(64);
        builder.Property(c => c.ClaimedUtc).IsConcurrencyToken();
        builder.HasIndex(c => new { c.Kind, c.ProviderBookingId });
    }
}
