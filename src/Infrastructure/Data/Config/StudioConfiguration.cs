using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.Username);
        builder.Property(c => c.Username).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(20).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.Username, b.BookingKey });
        builder.Property(b => b.Username).HasMaxLength(256);
        builder.Property(b => b.BookingKey).HasMaxLength(100);
        builder.HasIndex(b => b.BookingId).IsUnique();
        builder.Property(b => b.Kind).HasMaxLength(20).IsRequired();
        builder.Property(b => b.Status).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
    }
}
