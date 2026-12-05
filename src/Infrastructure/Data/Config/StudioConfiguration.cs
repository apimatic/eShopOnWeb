using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> b)
    {
        b.ToTable("StudioClientLinks");
        b.HasKey(x => x.ShopperKey);
        b.Property(x => x.ShopperKey).HasMaxLength(256);
        b.Property(x => x.Status).HasMaxLength(16).IsRequired();
        b.Property(x => x.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingClaimConfiguration : IEntityTypeConfiguration<StudioBookingClaim>
{
    public void Configure(EntityTypeBuilder<StudioBookingClaim> b)
    {
        b.ToTable("StudioBookingClaims");
        b.HasKey(x => new { x.ClientId, x.Kind, x.TargetId });
        b.Property(x => x.ClientId).HasMaxLength(64);
        b.Property(x => x.Kind).HasMaxLength(16);
        b.Property(x => x.TargetId).HasMaxLength(64);
        b.Property(x => x.Status).HasMaxLength(16).IsRequired();
        b.Property(x => x.StartTime).HasMaxLength(40);
        b.Property(x => x.EndTime).HasMaxLength(40);
    }
}

public class StudioCancelClaimConfiguration : IEntityTypeConfiguration<StudioCancelClaim>
{
    public void Configure(EntityTypeBuilder<StudioCancelClaim> b)
    {
        b.ToTable("StudioCancelClaims");
        b.HasKey(x => new { x.Kind, x.BookingId });
        b.Property(x => x.Kind).HasMaxLength(16);
        b.Property(x => x.OwnerClientId).HasMaxLength(64).IsRequired();
        b.Property(x => x.Status).HasMaxLength(16).IsRequired();
    }
}
