using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientConfiguration : IEntityTypeConfiguration<StudioClient>
{
    public void Configure(EntityTypeBuilder<StudioClient> builder)
    {
        builder.HasKey(c => c.UserId);
        builder.Property(c => c.UserId).HasMaxLength(450);
        builder.Property(c => c.State).HasMaxLength(20).IsRequired();
        builder.Property(c => c.MindbodyClientId).HasMaxLength(100);
        builder.Property(c => c.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.UserId, b.Kind, b.TargetKey });
        builder.Property(b => b.UserId).HasMaxLength(450);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.TargetKey).HasMaxLength(200);
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(100).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserId, b.Kind, b.BookingId });
    }
}
