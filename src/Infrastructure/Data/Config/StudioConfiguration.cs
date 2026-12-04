using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.Infrastructure.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.ToTable("StudioClients");
        builder.HasKey(c => c.UserKey);
        builder.Property(c => c.UserKey).HasMaxLength(256);
        builder.Property(c => c.Status).HasMaxLength(32).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.LeaseUntilUtc).IsConcurrencyToken(); // guards takeover of a stale claim
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBookings");
        builder.HasKey(b => new { b.OwnerUserKey, b.Kind, b.Target, b.Generation });
        builder.Property(b => b.OwnerUserKey).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(16);
        builder.Property(b => b.Target).HasMaxLength(64);
        builder.Property(b => b.State).HasMaxLength(32).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.LeaseUntilUtc).IsConcurrencyToken(); // guards takeover of a stale claim
        builder.HasIndex(b => new { b.OwnerUserKey, b.Kind, b.MindbodyBookingId });
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.ToTable("StudioCancellations");
        builder.HasKey(c => new { c.Kind, c.MindbodyBookingId });
        builder.Property(c => c.Kind).HasMaxLength(16);
        builder.Property(c => c.State).HasMaxLength(32).IsRequired();
        builder.Property(c => c.LeaseUntilUtc).IsConcurrencyToken(); // guards takeover of a stale claim
    }
}
