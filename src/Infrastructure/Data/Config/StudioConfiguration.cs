using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.Identity);
        builder.Property(c => c.Identity).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.ClientKey, b.Kind, b.TargetId });
        builder.Property(b => b.ClientKey).HasMaxLength(64);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.TargetId).HasMaxLength(128);
        builder.Property(b => b.State).HasMaxLength(16).IsRequired();
        builder.Property(b => b.BookingId).HasMaxLength(64);
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => new { c.Kind, c.BookingId });
        builder.Property(c => c.Kind).HasMaxLength(16);
        builder.Property(c => c.BookingId).HasMaxLength(64);
        builder.Property(c => c.ClientKey).HasMaxLength(64).IsRequired();
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
    }
}
