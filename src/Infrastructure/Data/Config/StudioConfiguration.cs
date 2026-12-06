using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.UserName);
        builder.Property(l => l.UserName).HasMaxLength(256);
        builder.Property(l => l.Status).IsRequired().HasMaxLength(20);
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.UserName, b.Kind, b.Key });
        builder.Property(b => b.UserName).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.Key).HasMaxLength(100);
        builder.Property(b => b.Status).IsRequired().HasMaxLength(20);
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64);
    }
}

public class StudioCancellationConfiguration : IEntityTypeConfiguration<StudioCancellation>
{
    public void Configure(EntityTypeBuilder<StudioCancellation> builder)
    {
        builder.HasKey(c => new { c.Kind, c.BookingId });
        builder.Property(c => c.Kind).HasMaxLength(20);
        builder.Property(c => c.UserName).IsRequired().HasMaxLength(256);
        builder.Property(c => c.Status).IsRequired().HasMaxLength(20);
    }
}
