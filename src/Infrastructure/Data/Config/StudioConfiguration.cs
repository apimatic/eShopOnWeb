using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(l => l.ShopperKey);
        builder.Property(l => l.ShopperKey).HasMaxLength(256);
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.Status).HasMaxLength(16).IsRequired();
        builder.Property(l => l.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.ShopperKey, b.Kind, b.TargetKey });
        builder.Property(b => b.ShopperKey).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.TargetKey).HasMaxLength(64);
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64);
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => b.BookingId).IsUnique();
    }
}
