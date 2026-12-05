using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.Email);
        builder.Property(c => c.Email).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.Key);
        builder.Property(b => b.Key).HasMaxLength(400);
        builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
        builder.Property(b => b.Owner).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
        builder.HasIndex(b => new { b.Kind, b.BookingId });
    }
}
