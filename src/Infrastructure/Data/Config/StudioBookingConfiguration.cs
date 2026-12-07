using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(booking => booking.BookingId);
        builder.Property(booking => booking.BookingId).HasMaxLength(64).IsRequired();
        builder.Property(booking => booking.Username).HasMaxLength(256).IsRequired();
        builder.Property(booking => booking.Kind).HasMaxLength(32).IsRequired();
        builder.Property(booking => booking.ClientId).HasMaxLength(64).IsRequired();
        builder.Property(booking => booking.Status).HasMaxLength(32).IsRequired();
    }
}
