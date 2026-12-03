using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.Identity);
        builder.Property(c => c.Identity).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.Identity, b.Kind, b.Reference });
        builder.Property(b => b.Identity).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(8);
        builder.Property(b => b.Reference).HasMaxLength(128);
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.ToTable("StudioCancellations");
        builder.HasKey(b => new { b.Identity, b.Kind, b.BookingId });
        builder.Property(b => b.Identity).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(8);
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
    }
}
