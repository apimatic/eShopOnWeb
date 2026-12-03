using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.UserKey);
        builder.Property(c => c.UserKey).HasMaxLength(256).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(64);
        builder.Property(c => c.State).HasMaxLength(16).IsRequired();
        // the state is the concurrency token: a transition only succeeds from the state that was read
        builder.Property(c => c.State).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.Kind, b.MindbodyClientId, b.Target, b.Generation });
        builder.Property(b => b.Kind).HasMaxLength(16).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Target).HasMaxLength(64).IsRequired();
        builder.Property(b => b.State).HasMaxLength(16).IsRequired().IsConcurrencyToken();
        builder.Property(b => b.OwnerUserKey).HasMaxLength(256).IsRequired();
        builder.Property(b => b.StartTime).HasMaxLength(40);
        builder.Property(b => b.EndTime).HasMaxLength(40);
        builder.HasIndex(b => new { b.Kind, b.BookingId }).HasFilter("[BookingId] IS NOT NULL");
        builder.HasIndex(b => b.OwnerUserKey);
    }
}
