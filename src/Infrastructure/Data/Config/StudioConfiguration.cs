using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.IdentityKey);
        builder.Property(l => l.IdentityKey).HasMaxLength(256);
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.State).IsRequired().HasMaxLength(16);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.BookingKey);
        builder.Property(b => b.BookingKey).HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.OwnerKey).IsRequired().HasMaxLength(256);
        builder.Property(b => b.MindbodyClientId).IsRequired().HasMaxLength(64);
        builder.Property(b => b.State).IsRequired().HasMaxLength(16);
        builder.Property(b => b.ClaimToken).IsConcurrencyToken();
        builder.HasIndex(b => new { b.OwnerKey, b.Kind, b.MindbodyId });
    }
}
