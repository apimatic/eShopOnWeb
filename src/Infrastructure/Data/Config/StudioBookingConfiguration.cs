using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(450);
        builder.Property(b => b.UserName).HasMaxLength(256).IsRequired();
        builder.Property(b => b.Kind).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(50).IsRequired();
        builder.Property(b => b.PartnerReference).HasMaxLength(64).IsRequired();
        // The store refuses a stale second transition (two concurrent cancels / a cancel racing a replay).
        builder.Property(b => b.Status).HasMaxLength(20).IsRequired().IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserName, b.Kind, b.MindbodyBookingId });
    }
}
