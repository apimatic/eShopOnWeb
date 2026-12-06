using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.BuyerName);
        builder.Property(c => c.BuyerName).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.HasIndex(c => c.MindbodyClientId).IsUnique().HasFilter("[MindbodyClientId] IS NOT NULL");
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.BuyerName, b.Kind, b.RefKey });
        builder.Property(b => b.BuyerName).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.RefKey).HasMaxLength(64);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.State).IsRequired().HasMaxLength(16);
        builder.HasIndex(b => new { b.BuyerName, b.Kind, b.BookingId });
    }
}
