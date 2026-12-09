using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.OwnerKey, b.Kind, b.TargetKey });
        builder.Property(b => b.OwnerKey).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.TargetKey).HasMaxLength(100);
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.Property(b => b.State).IsRequired().HasMaxLength(20);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.HasIndex(b => b.BookingId).IsUnique();
    }
}
