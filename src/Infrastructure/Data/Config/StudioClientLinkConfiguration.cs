using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.Infrastructure.Data.Config;

public class StudioClientLinkConfiguration : IEntityTypeConfiguration<StudioClientLink>
{
    public void Configure(EntityTypeBuilder<StudioClientLink> builder)
    {
        builder.HasKey(l => l.UserKey);
        builder.Property(l => l.UserKey).HasMaxLength(256);
        builder.Property(l => l.UserName).HasMaxLength(256).IsRequired();
        builder.Property(l => l.State).HasMaxLength(20).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(100);
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).HasMaxLength(300);
        builder.Property(b => b.Kind).HasMaxLength(20).IsRequired();
        builder.Property(b => b.UserKey).HasMaxLength(256).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(100).IsRequired();
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.Kind, b.MindbodyBookingId });
    }
}
