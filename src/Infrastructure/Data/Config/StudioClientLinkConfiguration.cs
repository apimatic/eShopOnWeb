using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.ToTable("StudioClientLink");
        builder.HasKey(l => l.UserId);
        builder.Property(l => l.UserId).HasMaxLength(450);
        builder.Property(l => l.State).HasMaxLength(20).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(100);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.ToTable("StudioBooking");
        builder.HasKey(b => new { b.UserId, b.Kind, b.TargetKey });
        builder.Property(b => b.UserId).HasMaxLength(450);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.TargetKey).HasMaxLength(100);
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(100).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserId, b.Kind, b.BookingId });
    }
}
