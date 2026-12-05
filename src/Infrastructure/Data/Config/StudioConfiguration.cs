using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserId);
        builder.Property(c => c.UserId).HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(20);
        builder.Property(c => c.ClientId).HasMaxLength(50);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.UserId, b.Kind, b.Key });
        builder.Property(b => b.UserId).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.Key).HasMaxLength(100);
        builder.Property(b => b.State).IsRequired().HasMaxLength(20);
        builder.Property(b => b.ClientId).IsRequired().HasMaxLength(50);
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserId, b.Kind, b.BookingId });
    }
}
