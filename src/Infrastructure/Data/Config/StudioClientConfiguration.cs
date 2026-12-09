using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.ShopperKey);
        builder.Property(c => c.ShopperKey).HasMaxLength(256);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.ShopperKey, b.Kind, b.Reference });
        builder.Property(b => b.ShopperKey).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(32);
        builder.Property(b => b.Reference).HasMaxLength(128);
        builder.Property(b => b.State).HasMaxLength(16).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
    }
}
