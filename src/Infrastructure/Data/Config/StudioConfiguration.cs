using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasMaxLength(256).ValueGeneratedNever();
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.ClaimKey);
        builder.Property(b => b.ClaimKey).HasMaxLength(300).ValueGeneratedNever();
        builder.HasIndex(b => b.BookingId);
        builder.Property(b => b.Buyer).IsRequired().HasMaxLength(256);
        builder.Property(b => b.Kind).IsRequired().HasMaxLength(16);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(16);
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => c.BookingId);
        builder.Property(c => c.BookingId).ValueGeneratedNever();
        builder.Property(c => c.State).IsRequired().HasMaxLength(16);
    }
}
