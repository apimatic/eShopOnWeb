using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserName);
        builder.Property(c => c.UserName).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(16);
        builder.Property(c => c.Version).IsRequired().HasMaxLength(32).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.BookingKey);
        builder.Property(b => b.BookingKey).HasMaxLength(450);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.UserName).IsRequired().HasMaxLength(256);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.ProviderBookingId).HasMaxLength(64);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16);
        builder.Property(b => b.Version).IsRequired().HasMaxLength(32).IsConcurrencyToken();
        builder.HasIndex(b => new { b.Kind, b.ProviderBookingId });
    }
}
