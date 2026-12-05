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
        builder.Property(l => l.State).HasMaxLength(20).IsRequired();
        builder.Property(l => l.MindbodyClientId).HasMaxLength(64);
        builder.Property(l => l.Version).IsConcurrencyToken();
    }
}

public class StudioBookingConfiguration : IEntityTypeConfiguration<StudioBooking>
{
    public void Configure(EntityTypeBuilder<StudioBooking> builder)
    {
        builder.HasKey(b => new { b.UserName, b.Kind, b.TargetKey });
        builder.Property(b => b.UserName).HasMaxLength(256);
        builder.Property(b => b.Kind).HasMaxLength(20);
        builder.Property(b => b.TargetKey).HasMaxLength(128);
        builder.Property(b => b.State).HasMaxLength(20).IsRequired();
        builder.Property(b => b.MindbodyClientId).HasMaxLength(64).IsRequired();
        builder.Property(b => b.Version).IsConcurrencyToken();
        builder.HasIndex(b => new { b.UserName, b.Kind, b.MindbodyBookingId });
    }
}
