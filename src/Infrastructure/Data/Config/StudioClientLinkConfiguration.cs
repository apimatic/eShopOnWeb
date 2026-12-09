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
        builder.Property(l => l.State).HasMaxLength(16).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.OwnerId).HasMaxLength(64).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(400);
        builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
        builder.Property(b => b.IdentityKey).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
        builder.Property(b => b.OwnerId).HasMaxLength(64).IsRequired();
        builder.HasIndex(b => new { b.Kind, b.BookingId });
    }
}
