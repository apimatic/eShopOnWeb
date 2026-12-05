using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.BookingKey);
        builder.Property(b => b.BookingKey).HasMaxLength(400).ValueGeneratedNever();
        builder.Property(b => b.UserKey).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(20);
        builder.Property(b => b.State).IsRequired().HasMaxLength(20);
        builder.Property(b => b.ConcurrencyToken).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserKey, b.Kind, b.MindbodyBookingId });
    }
}
