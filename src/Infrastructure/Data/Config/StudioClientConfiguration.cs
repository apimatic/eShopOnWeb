using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.ShopperUserName);
        builder.Property(c => c.ShopperUserName).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(16);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => b.ClaimKey);
        builder.Property(b => b.ClaimKey).HasMaxLength(450);
        builder.HasIndex(b => b.BookingId).IsUnique();
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.ShopperUserName).IsRequired().HasMaxLength(256);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16);
        builder.Property(b => b.Version).IsConcurrencyToken();
    }
}
