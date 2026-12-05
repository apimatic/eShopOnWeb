using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.ClientKey);
        builder.Property(c => c.ClientKey).HasMaxLength(256);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.Email).HasMaxLength(256);
        builder.Property(c => c.FirstName).HasMaxLength(128);
        builder.Property(c => c.LastName).HasMaxLength(128);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.ClientKey, b.Kind, b.TargetKey, b.Generation });
        builder.Property(b => b.ClientKey).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.TargetKey).HasMaxLength(64);
        builder.Property(b => b.State).HasMaxLength(16).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.HasIndex(b => b.BookingId).IsUnique();
    }
}

public class StudioBookingCancellationConfiguration : IEntityTypeConfiguration<StudioBookingCancellation>
{
    public void Configure(EntityTypeBuilder<StudioBookingCancellation> builder)
    {
        builder.HasKey(c => c.BookingId);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
    }
}
