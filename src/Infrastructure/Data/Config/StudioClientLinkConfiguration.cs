using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLinks");
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasMaxLength(450);
        builder.Property(l => l.State).HasMaxLength(20).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(100);
        builder.Property(l => l.Revision).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(300);
        builder.Property(b => b.UserId).HasMaxLength(450).IsRequired();
        builder.Property(b => b.Kind).HasMaxLength(20).IsRequired();
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(100).IsRequired();
        builder.Property(b => b.Revision).IsConcurrencyToken();
        builder.HasIndex(b => new { b.Kind, b.MindbodyBookingId });
    }
}
