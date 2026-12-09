using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClaimConfiguration : IEntityTypeConfiguration<StudioClaim>
{
    public void Configure(EntityTypeBuilder<StudioClaim> builder)
    {
        builder.HasKey(c => c.Key);
        builder.Property(c => c.Key).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(16).IsRequired();
    }
}

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.UserKey);
        builder.Property(c => c.UserKey).HasMaxLength(256);
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64).IsRequired();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.BookingId, b.Kind });
        builder.Property(b => b.BookingId).HasMaxLength(64);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.Owner).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.ClaimKey).HasMaxLength(256).IsRequired();
    }
}
