using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserKey);
        builder.Property(c => c.UserKey).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.UserKey, b.Kind, b.Reference });
        builder.Property(b => b.UserKey).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(8);
        builder.Property(b => b.Reference).HasMaxLength(64);
        builder.Property(b => b.Status).HasMaxLength(16).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.HasIndex(b => new { b.Kind, b.BookingId });
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.ToTable("StudioCancellations");
        builder.HasKey(c => new { c.Kind, c.BookingId });
        builder.Property(c => c.Kind).HasMaxLength(8);
        builder.Property(c => c.UserKey).HasMaxLength(256).IsRequired();
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
    }
}
