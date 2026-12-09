using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.ShopperKey);
        builder.Property(c => c.ShopperKey).HasMaxLength(256);
        builder.Property(c => c.NewId).IsRequired().HasMaxLength(32);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).HasMaxLength(64);
        builder.Property(b => b.ShopperKey).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.State).IsRequired().HasMaxLength(16);
        builder.Property(b => b.UpdatedUtc).IsConcurrencyToken();
        builder.HasIndex(b => b.ShopperKey);
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => c.BookingId);
        builder.Property(c => c.BookingId).HasMaxLength(64);
    }
}
