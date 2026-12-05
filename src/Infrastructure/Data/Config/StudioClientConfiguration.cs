using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.OwnerIdentity);
        builder.Property(c => c.OwnerIdentity).HasMaxLength(256);
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.BookingKey);
        builder.Property(b => b.BookingKey).HasMaxLength(400);
        builder.Property(b => b.OwnerIdentity).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.State).IsRequired().HasMaxLength(16);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.Kind, b.MindbodyId });
    }
}
