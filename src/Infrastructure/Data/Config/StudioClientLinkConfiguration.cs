using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(l => l.UserName);
        builder.Property(l => l.UserName).HasMaxLength(256);
        builder.Property(l => l.State).HasMaxLength(16).IsRequired().IsConcurrencyToken();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> builder)
    {
        builder.ToTable("StudioBookingClaims");
        builder.HasKey(c => new { c.UserName, c.Kind, c.Target });
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.Kind).HasMaxLength(16);
        builder.Property(c => c.Target).HasMaxLength(128);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired().IsConcurrencyToken();
        builder.Property(c => c.UpdatedUtc).IsConcurrencyToken();
        builder.Property(c => c.MindbodyBookingId).HasMaxLength(64);
        builder.HasIndex(c => new { c.Kind, c.MindbodyBookingId });
    }
}
